using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 2: Reiter (llama.cpp | Strata | exllamav3), Hinweis bei fehlender Engine und alles zu exllamav3 –
/// Einstellungen eines EXL3-Modells, Speicher-Schätzung, Suche und Download von Hugging Face, Ordner übernehmen und löschen.
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    /// <summary>Ordner in Data/Models/exl3, den noch kein Modell nutzt.</summary>
    private sealed class ExlFolderItem : Item { public string Folder = ""; public Exl3Config? Config; public long Weights; }

    private Canvas exlArea = null!;
    private TextBox xName = null!, xId = null!, xMore = null!;
    private ComboBox xContext = null!, xCache = null!, xVision = null!;
    private TextBlock xContextHint = null!, xVisionHint = null!, xMoeLabel = null!, xMoeHint = null!;
    private PlacementSwitch xPlacement = null!;
    private ComboBox xMoeKind = null!;
    private NumericUpDown xMoeCount = null!;
    /// <summary>Stelle des Hinweises hinter dem Anzahl-Feld.</summary>
    private double xMoeHintRight;
    private NumericUpDown xTtl = null!;
    private ExlSettings? xEdited;

    // Hugging Face im Reiter exllamav3
    private bool hfExl;
    private StackPanel hfSettingsLine = null!;
    private TextBlock hfVariantsHint = null!, hfDescription = null!;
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
        _ => !Setup.TabbyPresent(),
    };

    private static Tool ToolOf(Engine e) => e switch { Engine.Llama => Tool.LlamaCpp, Engine.Strata => Tool.Strata, Engine.Flm => Tool.Flm, _ => Tool.ExLlama };

    /// <summary>Aktiven Reiter hervorheben und die beiden Knöpfe unter der Liste passend beschriften.</summary>
    private void SwitchTabLook()
    {
        foreach (Button t in tabs) t.Classes.Set("accent", t.Tag is Engine e && e == engine);
        (leftA.Content, leftB.Content) = engine switch
        {
            Engine.Llama => ("+ Hugging Face …", "+ GGUF-Datei …"),
            Engine.Strata => ("+ Strata-Launcher …", "Neu einlesen"),
            Engine.Flm => ("+ Modell laden …", "Neu einlesen"),
            _ => ("+ Hugging Face …", "+ EXL3-Ordner …"),
        };
        Tip(leftA, engine switch
        {
            Engine.Llama => "GGUF-Modell auf Hugging Face suchen, ansehen und herunterladen",
            Engine.Strata => "Strata-Launcher öffnen: Modell einrichten (lädt es herunter) und als Preset speichern",
            Engine.Flm => "Modelle von FastFlowLM für die NPU ansehen und laden (von Hugging Face)",
            _ => "EXL3-Modell auf Hugging Face suchen, ansehen und herunterladen",
        });
        Tip(leftB, engine switch
        {
            Engine.Llama => "Eine GGUF-Datei von der Platte wählen (wird nach Data/Models/llama.cpp verschoben)",
            Engine.Strata => "Die Strata-Presets neu lesen",
            Engine.Flm => "Die Modelle von FastFlowLM neu lesen (z. B. nach „flm pull“ im Terminal)",
            _ => "Einen Ordner mit einem EXL3-Modell wählen (wird nach Data/Models/exl3 verschoben)",
        });
    }

    private async Task SwitchEngineAsync(Engine e)
    {
        if (e == engine) return;
        if (download != null) { HfReport("Erst den Download abwarten oder abbrechen.", K.Yellow); return; }
        if (changed && detail.IsVisible && current is ModelItem && !await YesNo("Die Änderungen sind noch nicht gespeichert. Verwerfen?"))
            return;
        changed = false;
        hfCts?.Cancel();
        engine = e;
        SwitchTabLook();
        current = null;
        lastSelection = -1;
        switchingSelection = true;
        list.Items.Clear();
        entries = new();
        switchingSelection = false;
        await LoadListAsync();
    }

    private async Task LeftAAsync()
    {
        if (engine == Engine.Strata) await OpenStrataAsync();
        else await ShowHfAsync();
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
            default: await ChooseExlFolderAsync(); break;
        }
    }

    /// <summary>Strata-Launcher (über den Manager: Grafikkarte frei machen, danach neue Presets übernehmen).</summary>
    private async Task OpenStrataAsync()
    {
        leftA.IsEnabled = missingButton.IsEnabled = false;
        clock.Stop();
        try { await manageStrata(); }
        finally
        {
            if (!closed) { leftA.IsEnabled = missingButton.IsEnabled = true; clock.Start(); }
        }
        MarkChanged = true;
        if (!closed && engine == Engine.Strata) await LoadListAsync();
    }

    /// <summary>Nichts gewählt: fehlt die Engine, deren Installation anbieten; sonst Hugging Face bzw. der Strata-Launcher.</summary>
    private void ShowEmpty()
    {
        if (EngineMissing(engine)) { ShowMissing(); return; }
        if (engine == Engine.Strata)
        {
            ShowNote("Noch keine Strata-Modelle",
                "Strata-Modelle richtet der Strata-Launcher ein: „von vorne einrichten“ wählen, ein Modell aussuchen (lädt es " +
                "herunter) und am Ende als Preset speichern. Der Manager übernimmt neue Presets danach automatisch als Modell.",
                "Strata-Launcher …");
            return;
        }
        ShowHfPage();
    }

    private void ShowMissing()
    {
        string text = engine switch
        {
            Engine.Llama => "llama.cpp führt GGUF-Modelle aus – ganz auf der Grafikkarte, gemischt oder nur auf dem Prozessor. " +
                            Updater.LlamaBuildText,
            Engine.Strata => "Strata führt schnelle Code- und Agent-Modelle aus und wird fest installiert (Terminalfenster). " +
                             "Modelle richtet danach der Strata-Launcher ein.",
            Engine.Flm => (Updater.Available(Tool.Flm) ? "" : "Keine passende NPU erkannt (" + Hardware.Summary() + ") – FastFlowLM braucht AMD Ryzen AI 300/400 (XDNA2).\n\n") +
                          "FastFlowLM führt kleine Sprachmodelle auf der NPU von AMD Ryzen AI aus – sparsam und neben einem Modell auf der " +
                          "Grafikkarte. Der Manager installiert dafür den NPU-Treiber und FastFlowLM per apt (Terminalfenster mit sudo). " +
                          "Modelle lädt man danach hier im Reiter.",
            _ => "exllamav3 führt EXL3-Modelle aus – sehr schnell, aber nur auf NVIDIA-Grafikkarten und ganz im Grafikspeicher " +
                 "(kein Auslagern auf den Prozessor). Der Manager installiert dafür TabbyAPI, den Server für exllamav3, mit eigener " +
                 "Python-Umgebung (PyTorch mit CUDA) über uv – im Terminalfenster, einige Minuten, ca. 6 GB.",
        };
        if (list.Items.Count > 0) text += "\n\nEingetragene Modelle sind so lange ausgeblendet; links lassen sie sich trotzdem ansehen und einstellen.";
        if (engine == Engine.Exl) text += "\n\nEXL3-Modelle lassen sich auch vorher schon herunterladen („+ Hugging Face …“).";
        ShowNote($"{Updater.ToolName(ToolOf(engine))} ist nicht installiert (optional)", text, "Installieren …");
    }

    private void ShowNote(string heading, string text, string? button)
    {
        changed = false;
        detail.IsVisible = hf.IsVisible = false;
        missingTitle.Text = heading;
        missingText.Text = text;
        missingButton.Content = button ?? "";
        missingButton.IsVisible = button != null;
        missingPanel.IsVisible = true;
    }

    private async Task InstallEngineAsync()
    {
        if (!EngineMissing(engine))
        {
            if (engine == Engine.Strata) await OpenStrataAsync();
            return;
        }
        Engine tab = engine;
        missingButton.IsEnabled = false;
        clock.Stop();
        try { await install(ToolOf(tab)); }
        finally
        {
            if (!closed) { missingButton.IsEnabled = true; clock.Start(); }
        }
        MarkChanged = true;
        if (!closed && engine == tab) await LoadListAsync();
    }

    // ================================================================== Einstellungen (exllamav3)

    private void BuildExlForm(Canvas f)
    {
        int y0 = 14, y1 = 78, y2 = y1 + GRowH, y3 = y2 + GRowH, y4 = y3 + GRowH;
        // Zeile 0: Betriebsart – nur VRAM oder (bei MoE-Modellen) Experten teils im RAM
        Caption(f, "Läuft auf", 14, y0 + 9, "Wo das Modell läuft – unter jedem Feld steht, ob es mit diesem Kontext und KV-Cache dafür geeignet ist.");
        xPlacement = At(f, new PlacementSwitch { Titles = new[] { "Nur VRAM", "RAM + VRAM" } }, GField, y0, GInner - GField + 14, 50);
        Tip(xPlacement, "Nur VRAM = alles auf der Grafikkarte (am schnellsten). RAM + VRAM = nur bei MoE-Modellen: ein Teil der Experten " +
                        "liegt im Arbeitsspeicher und rechnet auf dem Prozessor – langsamer, aber größere Modelle passen. " +
                        "Ein Klick stellt die kleinste passende Auslagerung ein.");
        xPlacement.Chosen += ExlModeChosen;

        // Zeile 1: MoE im RAM – Art und Anzahl
        const string moeTip = "Welche Experten im Arbeitsspeicher liegen (nur MoE-Modelle):\n" +
                              "• Experten je Schicht: in jeder Schicht die N selten genutzten Experten (--cpu-moe-split-experts) – häufig genutzte " +
                              "bleiben dynamisch im VRAM, CPU und GPU rechnen gleichzeitig; meist schneller.\n" +
                              "• Ganze Schichten: alle Experten der ersten N Schichten (--cpu-moe-offload-layers) – wie „MoE im RAM“ bei llama.cpp.";
        xMoeLabel = Caption(f, "MoE im RAM", 14, y1, moeTip);
        xMoeKind = At(f, Dropdown(0, "Experten je Schicht", "Ganze Schichten"), GField, y1);
        FitWidth(xMoeKind, 200);
        Tip(xMoeKind, moeTip);
        double countX = GField + xMoeKind.Width + 8;
        xMoeCount = At(f, Number(0, 999), countX, y1, 64, 32);
        Tip(xMoeCount, "Anzahl der ausgelagerten Experten je Schicht bzw. der ausgelagerten Schichten – mehr = weniger VRAM, aber langsamer");
        xMoeHint = Hint(f, "", GField, y1, GInner + 14 - GField);
        xMoeHintRight = countX + 72;

        // Zeile 2: Kontext | KV-Cache
        const string ctxTip = "Wie viel Text das Modell auf einmal sieht (Eingabe + Antwort), in Token. Mehr Kontext braucht mehr Grafikspeicher.";
        const string cacheTip = "KV-Cache von TabbyAPI (--cache-mode): Bits je Schlüssel und Wert. FP16 = genau, groß · 8 Bit = kaum Unterschied (empfohlen) · 4 Bit = klein, etwas ungenauer.";
        Caption(f, "Kontext", 14, y2, ctxTip);
        xContext = At(f, EditableDropdown(84), GField, y2);
        Tip(xContext, ctxTip);
        xContextHint = Hint(f, "", GField + 90, y2, GCol2Label - GField - 98);
        Caption(f, "KV-Cache", GCol2Label, y2, cacheTip);
        xCache = At(f, Dropdown(0, "FP16", "8 Bit", "6 Bit", "4 Bit"), GCol2Field, y2);
        FitWidth(xCache, 130);
        Tip(xCache, cacheTip);

        // Zeile 3: Bild | Entladen nach
        const string visTip = "Bilder verstehen (--vision true) – nur, wenn das Modell einen Bild-Encoder hat; braucht etwas mehr Grafikspeicher.";
        const string ttlTip = "Nach so vielen Minuten ohne Anfrage entlädt llama-swap das Modell. 0 = nie entladen.";
        Caption(f, "Bildverständnis", 14, y3, visTip);
        xVision = At(f, Dropdown(0, "aus", "an"), GField, y3);
        FitWidth(xVision, 80);
        Tip(xVision, visTip);
        xVisionHint = Hint(f, "", GField + 88, y3, GCol2Label - GField - 96);
        Caption(f, "Entladen nach", GCol2Label, y3, ttlTip);
        xTtl = At(f, Number(0, 10000), GCol2Field, y3, 64, 32);
        Tip(xTtl, ttlTip);
        Hint(f, "Min.", GCol2Field + 72, y3, GInner + 14 - GCol2Field - 72);

        // Zeile 4: Startparameter
        const string moreTip = "Weitere Schalter für TabbyAPI, z. B. --chunk-size 1024 (Übersicht: Tools/TabbyAPI/config_sample.yml)";
        Caption(f, "Startparameter", 14, y4, moreTip);
        xMore = At(f, Input("leer = Standard"), GField, y4, GInner + 14 - GField, 64);
        xMore.TextWrapping = TextWrapping.Wrap;
        xMore.VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top;
        Tip(xMore, moreTip);

        foreach (TextBox t in new[] { xName, xMore }) t.OnText(() => ExlFormChanged());
        xContext.PropertyChanged += (_, e) => { if (e.Property == ComboBox.TextProperty) ExlFormChanged(); };
        foreach (ComboBox c in new[] { xCache, xVision }) c.SelectionChanged += (_, _) => ExlFormChanged();
        xTtl.ValueChanged += (_, _) => ExlFormChanged();
        xMoeCount.ValueChanged += (_, _) => ExlFormChanged();
        // Andere Art gewählt: kleinste passende Anzahl dafür einstellen
        xMoeKind.SelectionChanged += (_, _) => { if (!filling && xPlacement.Selected == 1) ExlModeChosen(1); };
    }

    /// <summary>Betriebsart gewählt: nur VRAM = nichts auslagern; RAM + VRAM = kleinste passende Auslagerung der gewählten Art.</summary>
    private void ExlModeChosen(int mode)
    {
        if (xEdited == null) return;
        var (cfg, weights, _) = CurrentExl;
        if (mode == 1 && cfg?.IsMoe != true) { Status("RAM + VRAM geht bei exllamav3 nur mit MoE-Modellen.", K.Dimmed); return; }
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
        bool layersKind = xMoeKind.SelectedIndex == 1;
        xMoeKind.IsVisible = xMoeCount.IsVisible = hybrid;
        if (hybrid)
        {
            xMoeCount.Maximum = Math.Max(1, layersKind ? cfg!.MoeLayers : cfg!.Experts);
            xMoeCount.Value = Math.Clamp(layersKind ? x.MoeLayers : x.MoeExperts, 1, Max(xMoeCount));
        }
        xMoeHint.Text = hybrid ? (layersKind ? $"von {cfg!.MoeLayers} Schichten" : $"von {cfg!.Experts} je Schicht")
            : moe ? "keine – alles im VRAM"
            : "entfällt – kein MoE-Modell";
        xMoeHint.Fg(hybrid ? K.Dimmed : K.Text);
        double left = hybrid ? xMoeHintRight : GField;
        Move(xMoeHint, left, GInner + 14 - left);
    }

    /// <summary>EXL3-Modell bzw. -Ordner anzeigen (Teil von Display, läuft mit filling = true).</summary>
    private void DisplayExl(Item p)
    {
        edited = null;
        tune.IsVisible = false;
        activeForm = exlArea;
        ShowIdentity(1);
        bar.IsVisible = true;
        Canvas.SetTop(vramText, 190);
        save.IsVisible = discard.IsVisible = true;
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
            subtitle.Text = $"{mp.Model.Id}  ·  Data/Models/exl3/{mp.X.Folder}" + (weights > 0 ? $"  ·  {Gb(weights)}" : "");
            ShowRunning(mp);
            save.Content = "Speichern";
            measure.IsVisible = true;
            remove.Content = "Entfernen …";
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
            xId.Text = "(wird beim Eintragen vergeben: " + ConfigFile.FreeId(x.Folder, ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig))) + ")";
            subtitle.Text = $"Data/Models/exl3/{x.Folder}  ·  {Gb(weights)}  ·  noch nicht in config.yaml";
            runningText.Text = "";
            save.Content = "Eintragen";
            measure.IsVisible = false;
            remove.Content = "Ordner löschen …";
            changed = true;
        }
        ShowExlCapabilities(cfg, xEdited, origin);
        FillExlForm(xEdited, cfg);
        string folderPath = Path.Combine(Paths.Exl3Models, xEdited.Folder);
        FillParams(xEdited.Params, origin != null || File.Exists(Path.Combine(folderPath, "generation_config.json")));
        save.IsEnabled = changed;
        discard.IsEnabled = false;
        if (origin != null) _ = LoadHfRowAsync(origin, p);
        ApplyTab();
        ShowExlEstimate();
        ShowTests();
        CheckExlWarnings();
        LayoutSourceLine();
    }

    private void FillExlForm(ExlSettings x, Exl3Config? cfg)
    {
        xName.Text = ModelBlock.WithoutPrefix(x.Name);
        xContext.Items.Clear();
        int max = cfg?.ContextTrained > 0 ? cfg.ContextTrained : int.MaxValue;
        foreach (int k in ContextSteps.Where(k => k * 1024 <= max)) xContext.Items.Add(k + "k");
        xContext.Text = x.Context % 1024 == 0 ? x.Context / 1024 + "k" : x.Context.ToString();
        xContextHint.Text = cfg?.ContextTrained > 0 ? "bis " + ContextShort(cfg.ContextTrained) : "";
        // Eigene Kombination (z. B. 8,4) als fünfter Eintrag – bleibt, solange er gewählt ist
        while (xCache.Items.Count > 4) xCache.Items.RemoveAt(4);
        int ci = Array.IndexOf(ExLlama.CacheModes, x.CacheMode);
        if (ci < 0)
        {
            (int k, int v) = ExLlama.CacheBits(x.CacheMode);
            xCache.Items.Add($"K {k} / V {v} Bit (eigene)");
            xCache.SelectedIndex = 4;
        }
        else xCache.SelectedIndex = ci;
        xVision.SelectedIndex = x.Vision ? 1 : 0;
        ShowExlMoe(x, cfg);
        xVisionHint.Text = cfg == null ? "" : cfg.Vision ? "das Modell kann Bilder" : "das Modell kann keine Bilder";
        xTtl.Value = Math.Clamp(x.Ttl / 60, 0, 10000);
        xMore.Text = string.Join(" ", x.More);
    }

    private void ExlFormChanged()
    {
        if (filling || xEdited == null) return;
        ExlSettings x = xEdited;
        x.Name = ModelBlock.WithPrefix("exllamav3", xName.Text ?? "");
        if (ReadContext(xContext.Text ?? "") is int k) x.Context = k;
        if (xCache.SelectedIndex is >= 0 and < 4) x.CacheMode = ExLlama.CacheModes[xCache.SelectedIndex];
        x.Vision = xVision.SelectedIndex == 1;
        x.Ttl = Val(xTtl) * 60;
        x.More = LlamaSettings.Words(xMore.Text ?? "");
        bool hybrid = xPlacement.Selected == 1;
        bool layersKind = xMoeKind.SelectedIndex == 1;
        x.MoeLayers = hybrid && layersKind ? Val(xMoeCount) : 0;
        x.MoeExperts = hybrid && !layersKind ? Val(xMoeCount) : 0;
        if (hybrid) xMoeHint.Text = layersKind ? $"von {Max(xMoeCount)} Schichten" : $"von {Max(xMoeCount)} je Schicht";
        changed = true;
        save.IsEnabled = true;
        discard.IsEnabled = current is ModelItem;
        alias.IsEnabled = false;   // Alias kopiert den gespeicherten Stand
        var (cfg, _, origin) = CurrentExl;
        ShowExlCapabilities(cfg, x, origin);
        ShowExlEstimate();
        ShowTests();
        CheckExlWarnings();
    }

    private void ShowExlCapabilities(Exl3Config? cfg, ExlSettings x, string? origin)
    {
        ClearChips();
        AddChip(Chip("Text", K.Text));
        if (x.Vision && cfg?.Vision != false) AddChip(Chip("Bild ✓", K.Green, "Bildverständnis ist eingeschaltet (--vision true)"));
        else if (cfg?.Vision == true) AddChip(Chip("Bild (aus)", K.Yellow, "Das Modell kann Bilder – dafür „Bildverständnis“ einschalten"));
        else AddChip(Chip("kein Bild", K.Dimmed));
        AddChip(cfg?.IsMoe == true
            ? Chip("EXL3", K.Blue, "exllamav3 über TabbyAPI – MoE-Experten können teils im Arbeitsspeicher liegen")
            : Chip("EXL3 · nur GPU", K.Blue, "exllamav3 über TabbyAPI – läuft ganz im Grafikspeicher"));
        if (cfg?.IsMoe == true)
            AddChip(Chip($"MoE {cfg.ExpertsActive}/{cfg.Experts} Experten", K.Yellow,
                         "Mixture of Experts: viele Gewichte, aber nur wenige je Token aktiv – Experten können in den RAM"));
        if (cfg != null)
        {
            if (cfg.Bpw is double b) AddChip(Chip($"{b:0.##} bpw", K.Text, "Bits je Gewicht (Quantisierung)"));
            if (cfg.Architecture != null) AddChip(Chip(cfg.Architecture, K.Dimmed, "Architektur"));
            if (cfg.Layers > 0) AddChip(Chip($"{cfg.Layers} Schichten", K.Dimmed));
            if (cfg.AttentionLayers > 0 && cfg.AttentionLayers < cfg.Layers)
                AddChip(Chip($"{cfg.AttentionLayers} mit KV-Cache", K.Dimmed, "Hybrides Modell: nur diese Schichten brauchen KV-Cache"));
            if (cfg.ContextTrained > 0) AddChip(Chip($"max. {cfg.ContextTrained / 1024}k Kontext", K.Dimmed, "trainierte Kontextlänge"));
        }
        if (ExLlama.NgramBytes(x.FolderPath) is long ng and > 0)
            AddChip(Chip($"n-gram {Gb(ng)} (Platte)", K.Dimmed,
                         "n-gram-Tabelle: exllamav3 liest sie je Token von der Platte (SSD empfohlen) – belegt weder VRAM noch RAM. " +
                         "Mit dem Startparameter --ngram-ram true liegt sie im Arbeitsspeicher (schneller, braucht so viel RAM)."));
        if (origin != null)
        {
            sourceLink.Content = NoKeys("Hugging Face: " + origin);
            sourceLink.Tag = "https://huggingface.co/" + origin;
            sourceLink.IsVisible = true;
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
            vramText.Text = "Ordner fehlt oder ohne Gewichte (safetensors) – keine Schätzung.";
            fit.IsVisible = false;
            return;
        }
        Estimate s = ExLlama.Calculate(weights, cfg, x);
        bar.Set(s, total, measVram, RamBytes(), RamFreeBytes(), measRam);
        xPlacement.SetChecks(ExlCheck(x, weights, cfg));
        var t = new List<string>();
        (string rating, _) = Rating(s.Gpu);
        t.Add($"Grafikkarte ≈ {Gb(s.Gpu)}" + (rating.Length > 0 ? $" – {rating}" : ""));
        if (s.Ram > 64L << 20)
        {
            (double ramUsed, double ramTotal) = SystemInfo.Ram();
            t.Add($"Arbeitsspeicher ≈ {Gb(s.Ram)} (frei {ramTotal - ramUsed:0.0} GB)" + (s.Ram > LlamaModels.RamBudget(ramTotal) ? " – zu wenig RAM" : ""));
        }
        long budget = Budget;
        if (budget > 0 && cfg != null)
        {
            int maxK = ExLlama.MaxContext(weights, cfg, x.CacheMode, budget, x.MoeLayers, x.MoeExperts);
            t.Add(maxK == 0
                ? (cfg.IsMoe && !x.Hybrid ? "Passt nicht in den VRAM – „RAM + VRAM“ lagert Experten aus." : "Passt nicht in die Grafikkarte – kleinere Variante (weniger bpw) nehmen.")
                : $"Kontext passt bis ca. {maxK / 1024}k" + (cfg.ContextTrained > 0 && maxK >= cfg.ContextTrained ? " (= Maximum des Modells)" : ""));
        }
        if (cfg == null) t.Add("config.json ist nicht lesbar – ohne KV-Cache geschätzt.");
        vramText.Text = string.Join("\n", t);
        fit.IsVisible = budget > 0 && cfg != null && s.Gpu > budget;
    }

    private void CheckExlWarnings()
    {
        if (xEdited == null) return;
        var (cfg, _, _) = CurrentExl;
        var w = new List<string>();
        string color = K.Yellow;
        if (current is ModelItem { FileMissing: true, X: ExlSettings mx })
        {
            w.Add($"Der Modellordner fehlt: Data/Models/exl3/{mx.Folder} (oder darin config.json) – das Modell ist in llama-swap ausgeblendet.");
            color = K.Red;
        }
        if (!Setup.TabbyPresent())
            w.Add("exllamav3 ist nicht installiert – das Modell ist ausgeblendet, bis es installiert ist (Statusfenster → Versionen).");
        if (xEdited.Vision && cfg != null && !cfg.Vision)
            w.Add("Bildverständnis ist an, aber das Modell hat keinen Bild-Encoder (vision_config fehlt in config.json).");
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
        if (!fits) Status("Passt auch mit kleinem Kontext nicht – eine kleinere Variante (weniger bpw) nehmen.", K.Red);
    }

    // ================================================================== Speichern, Entfernen, Ordner übernehmen

    private async Task SaveExlAsync()
    {
        if (xEdited == null || current == null) return;
        ExlSettings x = xEdited;
        if (ModelBlock.WithoutPrefix(x.Name).Length == 0) { Status("Bitte einen Namen angeben.", K.Red); return; }
        if (!ParamsValid()) return;
        if (ReadContext(xContext.Text ?? "") == null) { Status("Kontext bitte als Zahl angeben, z. B. 32k oder 32768.", K.Red); return; }
        save.IsEnabled = false;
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
            Status("Gespeichert – llama-swap startet neu …", K.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            if (restarted) Status("Gespeichert. llama-swap ist neu gestartet – „Testen“ misst den echten Verbrauch und das Tempo.", K.Green);
            else Status("Gespeichert." + RestartDeferred, K.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, K.Red); save.IsEnabled = true; }
    }

    private async Task RemoveExlAsync()
    {
        if (current is ExlFolderItem f)
        {
            string path = Path.Combine(Paths.Exl3Models, f.Folder);
            if (!await YesNo($"Ordner Data/Models/exl3/{f.Folder} ({Gb(f.Weights + ExLlama.NgramBytes(path))}) in den Papierkorb legen?", HintKind.Warning)) return;
            try { await Task.Run(() => FileOps.Trash(path)); }
            catch (Exception ex) { Status(ex.Message, K.Red); return; }
            current = null;
            changed = false;
            await LoadListAsync();
            return;
        }
        if (current is not ModelItem { X: ExlSettings x } mp) return;
        ConfigFile.Model m = mp.Model;
        List<string>? aliases = await AskAliasesAsync(mp);
        if (aliases == null) return;
        var ids = new List<string> { m.Id };
        ids.AddRange(aliases);
        // Den Ordner nur anbieten, wenn kein anderes Modell ihn nutzt
        bool shared = ConfigFile.Models().Where(o => !ids.Contains(o.Id) && o.Kind == "exllamav3")
            .Any(o => ConfigFile.Block(o.Id) is List<string> b && string.Equals(ExLlama.Folder(string.Join("\n", b)), x.Folder, StringComparison.OrdinalIgnoreCase));
        bool offer = Directory.Exists(x.FolderPath) && !shared;
        bool? withFolder = offer
            ? await YesNoCancel(
                $"„{mp.Name}“ ({m.Id}) aus config.yaml entfernen.\n\nAuch den Modellordner in den Papierkorb legen?\n  • Data/Models/exl3/{x.Folder}" +
                (mp.XWeights > 0 ? $" ({Gb(mp.XWeights)})" : "") + "\n\nJa = Eintrag und Ordner   ·   Nein = nur den Eintrag")
            : await OkCancel($"„{mp.Name}“ ({m.Id}) wirklich entfernen?", HintKind.Warning) ? false : null;
        if (withFolder == null) return;
        remove.IsEnabled = false;
        try
        {
            foreach (string id in ids.Where(loaded.Contains)) await swap.UnloadAsync(id);
            ConfigFile.Remove(ids);
            foreach (string id in ids) ModelTests.Forget(id);
            current = null;
            changed = false;
            Status("Entfernt – llama-swap startet neu …", K.Yellow);
            // Ordner löschen: sofort neu starten (TabbyAPI ist danach beendet, der Ordner wird nicht mehr benutzt)
            bool restarted = await RestartAsync(now: withFolder == true);
            if (withFolder == true) await Task.Run(() => FileOps.Trash(x.FolderPath));
            await LoadListAsync();
            Status($"„{m.Id}“ entfernt" + (withFolder == true ? ", Ordner im Papierkorb." : ".") + (restarted ? "" : RestartDeferred), restarted ? K.Green : K.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, K.Red); }
        finally { remove.IsEnabled = true; }
    }

    /// <summary>Ordner mit einem EXL3-Modell wählen und nach Data/Models/exl3 verschieben.</summary>
    private async Task ChooseExlFolderAsync()
    {
        IReadOnlyList<IStorageFolder> picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Ordner mit einem EXL3-Modell wählen (config.json und .safetensors)", AllowMultiple = false,
            SuggestedStartLocation = await StartFolderAsync(),
        });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not string selected) return;
        string source = selected.TrimEnd('/');
        string folderName = Path.GetFileName(source);
        string config = Path.Combine(source, "config.json");
        if (!File.Exists(config) || Directory.GetFiles(source, "*.safetensors", SearchOption.AllDirectories).Length == 0)
        {
            await Dialog("Der Ordner enthält kein Modell: config.json und .safetensors-Dateien fehlen.", HintKind.Warning, 0, "OK");
            return;
        }
        if (!File.ReadAllText(config).Contains("exl3", StringComparison.OrdinalIgnoreCase)
            && !await YesNo("In config.json steht nichts von EXL3 – das ist vermutlich kein exllamav3-Modell. Trotzdem übernehmen?"))
            return;
        if (!string.Equals(Path.GetDirectoryName(source), Paths.Exl3Models, StringComparison.Ordinal))
        {
            string target = Path.Combine(Paths.Exl3Models, folderName);
            if (Directory.Exists(target)) { await Dialog($"In Data/Models/exl3 liegt schon ein Ordner {folderName}.", HintKind.Warning, 0, "OK"); return; }
            if (!await OkCancel($"{folderName} nach Data/Models/exl3 verschieben (dort sucht TabbyAPI die Modelle)?")) return;
            Directory.CreateDirectory(Paths.Exl3Models);
            Status("verschiebe nach Data/Models/exl3 … (über Laufwerke hinweg dauert das)", K.Yellow);
            try { await Task.Run(() => FileOps.MoveDirectory(source, target)); }
            catch (Exception ex) { Status(ex.Message, K.Red); return; }
        }
        await LoadListAsync(selectedFile: folderName);
    }

    // ================================================================== Hugging Face (EXL3)

    /// <summary>Suche umstellen: GGUF (llama.cpp) oder EXL3 (exllamav3). Beim Wechsel wird die alte Suche geleert.</summary>
    private void PrepareHf(bool exl)
    {
        if (hfExl != exl || hfFlm)
        {
            hfExl = exl;
            hfFlm = false;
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
            FillHfContext(0);
        }
        hfHeading.Text = "Von Hugging Face hinzufügen";
        hfVariantsTitle.Text = "Variante (Quantisierung)";
        hfSort.IsVisible = hfSettingsLine.IsVisible = true;
        hfDescription.Text = exl
            ? "Nur Repos mit EXL3-Modellen (exllamav3, nur NVIDIA). Ohne Download: Varianten (bpw), Größe und ob sie in die Grafikkarte passen."
            : "Nur Repos mit GGUF-Dateien. Ohne Download: Fähigkeiten, Größe und ob es in die Grafikkarte passt.";
        hfSearch.PlaceholderText = exl
            ? "Suchbegriff (z. B. qwen3), Repo/Adresse (turboderp/Qwen3-8B-exl3) oder leer für alle"
            : "Suchbegriff (z. B. qwen3 vl), Repo/Adresse (unsloth/Qwen3-8B-GGUF) oder leer für alle";
        hfVariantsHint.Text = exl
            ? "mehr bpw = genauer, aber größer · 4 bpw ist meist ein guter Kompromiss"
            : "kleiner = weniger Speicher, etwas ungenauer · Q4_K_M ist meist ein guter Kompromiss";
        // „Läuft auf“: bei GGUF nur VRAM, RAM + VRAM oder nur CPU, bei EXL3 nur VRAM bzw. RAM + VRAM (nur MoE-Modelle)
        string[] places = exl ? new[] { "Nur VRAM", "RAM + VRAM" } : HfGgufPlaces;
        if (!hfPlacement.Items.Cast<object>().Select(o => o.ToString()).SequenceEqual(places))
        {
            hfPlacement.Items.Clear();
            foreach (string p in places) hfPlacement.Items.Add(p);
            hfPlacement.SelectedIndex = 0;
        }
        ShowHfSettings();
        CheckHfButton();
    }

    /// <summary>Zeile unter den Varianten: Bildverständnis nur bei GGUF, „Läuft auf“ bei GGUF und bei EXL3-MoE-Modellen.</summary>
    private void ShowHfSettings()
    {
        bool place = !hfExl || hfExlConfig?.IsMoe == true;
        for (int i = 0; i < 4 && i < hfSettingsLine.Children.Count; i++) hfSettingsLine.Children[i].IsVisible = i < 2 ? !hfExl : place;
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
        ClearHfChips();
        hfTitle.Text = selection.Id;
        hfInfo.Text = "";
        hfLink.Tag = "https://huggingface.co/" + selection.Id;
        hfLink.Content = "Auf Hugging Face öffnen";
        hfLink.IsVisible = true;
        CheckHfButton();
        HfReport("lade Angaben und Varianten (Zweige) …", K.Yellow);
        try
        {
            Task<HfModel> infoT = HuggingFace.InfoAsync(selection.Id, ct);
            Task<List<Exl3Variant>> variantsT = ExLlama.VariantsAsync(selection.Id, ct);
            HfModel m;
            try { m = await infoT; } catch (Exception ex) when (ex is not OperationCanceledException) { m = selection; HfReport(ex.Message, K.Red); }
            List<Exl3Variant> variants = await variantsT;
            if (ct.IsCancellationRequested) return;
            hfModel = m;
            hfCache[m.Id] = m;
            ShowHfExlChips(m, null);
            var info = new List<string>();
            if (m.Base != null) info.Add("Basismodell: " + m.Base);
            if (m.License != null) info.Add("Lizenz: " + m.License);
            if (m.MarkChanged is DateTime d) info.Add("aktualisiert " + d.ToString("dd.MM.yyyy"));
            if (m.Downloads > 0) info.Add($"↓ {HuggingFace.Number(m.Downloads)} Downloads (30 Tage)");
            if (m.Likes > 0) info.Add($"♥ {HuggingFace.Number(m.Likes)}");
            if (m.Locked) info.Add("⚠ Zugang nur nach Anmeldung/Lizenz-Bestätigung (HF_TOKEN)");
            hfInfo.Text = string.Join("   ·   ", info);

            foreach (Exl3Variant v in variants)
            {
                Exl3Variant variant = v;
                hfVariants.Items.Add(Row(variant, 30, (g, r) => DrawHfExlVariant(g, r, variant)));
            }
            if (variants.Count == 0) { HfReport("Keine EXL3-Varianten in diesem Repo (Ordner mit config.json und .safetensors).", K.Red); return; }
            Exl3Variant sample = variants.FirstOrDefault(v => v.Bpw is >= 3.9 and <= 4.3) ?? variants[variants.Count / 2];
            Select(hfVariants, sample);

            HfReport("lese config.json für die Speicher-Schätzung …", K.Yellow);
            hfExlConfig = await ExLlama.ConfigAsync(m.Id, sample, ct);
            if (ct.IsCancellationRequested) return;
            ShowHfExlChips(m, hfExlConfig);
            FillHfContext(hfExlConfig?.ContextTrained ?? 0);
            ShowHfSettings();
            Redraw(hfVariants);
            // Vorauswahl: größte Variante, die bei gewähltem Kontext ganz in die Grafikkarte passt; sonst (MoE) die größte für RAM + VRAM
            if (Budget > 0 && hfExlConfig != null)
            {
                Exl3Variant? top = variants.Where(v => HfExlEstimate(v)?.Gpu <= Budget * 0.92).OrderByDescending(v => v.Weights).FirstOrDefault();
                if (top != null) { Select(hfVariants, top); hfPlacement.SelectedIndex = 0; }
                else if (HfExlMoe && variants.Where(v => HfExlHybrid(v)?.Fit == Fitness.Good).OrderByDescending(v => v.Weights).FirstOrDefault() is Exl3Variant h)
                {
                    Select(hfVariants, h);
                    hfPlacement.SelectedIndex = 1;
                }
            }
            HfReport(hfExlConfig == null ? "Variante wählen. config.json war nicht lesbar – die Schätzung fehlt."
                : HfExlMoe ? "Variante wählen. Rechts: Bedarf nur im VRAM und mit Experten teils im RAM (bei gewähltem Kontext, KV-Cache 8 Bit)."
                : "Variante wählen. Rechts steht der geschätzte Grafikspeicher bei gewähltem Kontext (KV-Cache 8 Bit).", K.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HfReport(ex.Message, K.Red); }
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
        ClearHfChips();
        AddHfChip(Chip("Text", K.Text));
        AddHfChip(cfg?.Vision == true || (cfg == null && m.Image) ? Chip("Bild ✓", K.Green, "Hat einen Bild-Encoder (vision_config)") : Chip("kein Bild", K.Dimmed));
        if (m.Tools) AddHfChip(Chip("Werkzeuge", K.Blue));
        if (m.Thinking) AddHfChip(Chip("Denken", K.Blue));
        if (cfg?.Architecture != null) AddHfChip(Chip(cfg.Architecture, K.Dimmed));
        if (cfg?.IsMoe == true) AddHfChip(Chip($"MoE {cfg.ExpertsActive}/{cfg.Experts} Experten", K.Yellow,
                                               "Mixture of Experts: Experten können teils in den RAM (Betriebsart „RAM + VRAM“)"));
        if (cfg?.Layers > 0) AddHfChip(Chip($"{cfg.Layers} Schichten", K.Dimmed));
        if (Tags(hfVariants).OfType<Exl3Variant>().Select(v => v.Ngram).FirstOrDefault(n => n > 0) is long ng and > 0)
            AddHfChip(Chip($"n-gram {Gb(ng)} (Platte)", K.Dimmed,
                           "n-gram-Tabelle: wird mit heruntergeladen, exllamav3 liest sie je Token von der Platte – belegt weder VRAM noch RAM. " +
                           "Die Größe links ist der ganze Download, die Schätzung rechts zählt sie nicht mit."));
        if (cfg?.ContextTrained > 0) AddHfChip(Chip($"max. {cfg.ContextTrained / 1024}k Kontext", K.Dimmed));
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

    private void DrawHfExlVariant(DrawingContext g, Avalonia.Rect r, Exl3Variant v)
    {
        bool exists = hfModel != null && File.Exists(Path.Combine(Paths.Exl3Models, ExLlama.FolderName(hfModel.Id, v), "config.json"));
        // MoE: zwei Spalten – nur VRAM und RAM + VRAM
        bool moe = HfExlMoe;
        double cols = moe ? 460 : 210;
        Draw.Text(g, v.Label + (exists ? "   (schon geladen)" : ""), new Avalonia.Rect(10, 0, r.Width - cols - 150, r.Height), K.Text, vcenter: true);
        Draw.Text(g, Gb(v.Size), new Avalonia.Rect(r.Width - cols - 140, 0, 130, r.Height), K.Dimmed, right: true, vcenter: true);
        string text;
        string color;
        if (HfExlEstimate(v) is Estimate s)
        {
            (string rating, string f) = Rating(s.Gpu);
            text = (moe ? "VRAM " : "") + $"≈ {Gb(s.Gpu)}" + (rating.Length > 0 ? $"  {(rating == "passt" ? "✓" : rating == "knapp" ? "~" : "✗")} {rating}" : "");
            color = f;
        }
        else { text = hfModel == null ? "…" : ""; color = K.Dimmed; }
        Draw.Text(g, text, new Avalonia.Rect(r.Width - cols, 0, 200, r.Height), color, right: true, vcenter: true);
        if (moe && HfExlHybrid(v) is ExlModeCheck h)
        {
            string ht = h.Fit switch
            {
                Fitness.NotNeeded => "RAM + VRAM: nicht nötig",
                Fitness.Good => $"{Gb(h.Use.Gpu)} + {Gb(h.Use.Ram)} RAM  ✓",
                _ => $"RAM + VRAM  ✗ {h.Text}",
            };
            Draw.Text(g, ht, new Avalonia.Rect(r.Width - 250, 0, 240, r.Height), PlacementSwitch.ColorOf(h.Fit), right: true, vcenter: true);
        }
    }

    /// <summary>Gewählte EXL3-Variante: Aufteilung der Schätzung in der Statuszeile.</summary>
    private void HfExlVariantChanged()
    {
        if (!hfExl || download != null || Selected(hfVariants) is not Exl3Variant v || HfExlEstimate(v) is not Estimate s) return;
        if (HfExlMoe && hfPlacement.SelectedIndex == 1 && HfExlHybrid(v) is { } h)
        {
            string count = h.Ideal.MoeExperts > 0 ? $"{h.Ideal.MoeExperts} von {hfExlConfig!.Experts} Experten je Schicht im RAM" : "";
            HfReport($"{v.Label}, RAM + VRAM: VRAM ≈ {Gb(h.Use.Gpu)} + RAM ≈ {Gb(h.Use.Ram)}" + (count.Length > 0 ? $" ({count})" : $" – {h.Text}"),
                     h.Fit == Fitness.Bad ? K.Red : K.Dimmed);
            return;
        }
        HfReport($"{v.Label}: Gewichte {Gb(s.Weights)} + KV-Cache {Gb(s.Context)} + Puffer {Gb(s.Buffer)} ≈ {Gb(s.Gpu)}", K.Dimmed);
    }

    private async Task HfExlDownloadAsync()
    {
        if (hfModel == null || Selected(hfVariants) is not Exl3Variant v) return;
        string repo = hfModel.Id;
        string folder = ExLlama.FolderName(repo, v);
        if (ExLlama.Used().Contains(folder)
            && !await YesNo($"{folder} ist schon als Modell eingetragen. Trotzdem ein weiteres Modell damit anlegen (z. B. mit anderem Kontext)?"))
            return;
        int ctx = Math.Min(HfContextValue, hfExlConfig?.ContextTrained > 0 ? hfExlConfig.ContextTrained : int.MaxValue);

        download = new CancellationTokenSource();
        hfLoad.IsEnabled = false;
        hfCancel.Content = "Download abbrechen";
        hfProgress.IsVisible = true;
        hfProgress.Value = 0;
        var progress = new Progress<(string Text, double Share)>(x =>
        {
            HfReport(x.Text, K.Yellow);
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
            HfReport("Eingetragen.", K.Yellow);
            hfProgress.IsVisible = false;
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            Status($"„{id}“ ist eingetragen" + (e.Hybrid ? " – Experten teils im RAM, damit es passt." : e.Context < before || e.CacheMode != "8,8" ? " – Kontext bzw. KV-Cache automatisch so eingestellt, dass es in die Grafikkarte passt." : ".") +
                   (!Setup.TabbyPresent() ? " exllamav3 ist noch nicht installiert – bis dahin bleibt das Modell ausgeblendet." : restarted ? " Einstellungen hier anpassen, dann „Testen“." : RestartDeferred),
                   restarted ? K.Green : K.Yellow);
        }
        catch (OperationCanceledException) { HfReport($"Abgebrochen. Halb geladene Dateien (.part) liegen in Data/Models/exl3/{folder} und können gelöscht werden.", K.Red); }
        catch (Exception ex) { HfReport(ex.Message, K.Red); }
        finally
        {
            download?.Dispose();
            download = null;
            hfCancel.Content = "Abbrechen";
            if (!closed) { hfProgress.IsVisible = false; CheckHfButton(); }
        }
    }
}
