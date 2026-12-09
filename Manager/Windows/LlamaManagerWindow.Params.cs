using System.Globalization;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 3: Anfrage-Parameter (filters.setParams) für alle Engines, Strata-Einträge bearbeiten (Name, Entladen nach,
/// Bild, Parameter) und Aliase – eigene Einträge in config.yaml, Kopie eines Modells mit eigenem Namen und eigenen Einstellungen.
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    /// <summary>Bearbeiteter Strata-Eintrag (Platzierung und Kontext bleiben beim Strata-Launcher).</summary>
    private sealed class StrataEdit
    {
        public string Name = "";
        public int Ttl;
        public bool Vision;
        public List<KeyValuePair<string, string>> Params = new();
    }

    /// <summary>Eine Zeile „+ Parameter“: API-Name dieser Engine, Katalogeintrag (null = unbekannter Name aus config.yaml), Feld.</summary>
    private sealed class ParamRow
    {
        public string Api = "";
        public ParamDef? Def;
        public TextBox Box = null!;
    }

    /// <summary>Eintrag der Auswahl „Denken“: Text und was nach setParams geht (Key null = nichts setzen).</summary>
    private sealed record ThinkChoice(string Text, string? Key, string? Value);

    private Panel paramArea = null!;
    private TextBox pTemp = null!;
    private ComboBox pThinking = null!;
    private Label pThinkHint = null!, pSource = null!;
    private Button pAdd = null!, pSuggest = null!;
    private ToolTip paramTips = null!;
    private readonly List<ParamRow> pRows = new();
    /// <summary>Beschriftungen und ✕-Knöpfe des letzten Aufbaus (die Felder gehören den ParamRows und bleiben).</summary>
    private readonly List<Control> pRowControls = new();
    private List<ThinkChoice> thinkChoices = new();
    private ThinkingInfo thinking = ThinkingInfo.Unknown;
    /// <summary>Denkmodus eines FastFlowLM-Modells nur aus dem Katalog (Vorlage nicht gefunden).</summary>
    private bool thinkingFromCatalog;
    /// <summary>Hat das angezeigte Modell Anfrage-Parameter (llama.cpp, exllamav3, Strata)?</summary>
    private bool paramsAvailable;
    /// <summary>Reiter „Anfrage-Parameter“ gewählt (bleibt beim Wechsel des Modells).</summary>
    private bool paramTab;

    private Button alias = null!;
    private CancellationTokenSource? suggestCts;

    // Strata: bearbeitbare Felder im Bereich „Modell“
    private TextBox sName = null!;
    private NumberBox sTtl = null!;
    private ComboBox sVision = null!;
    private StrataEdit? sEdited;
    /// <summary>Beschriftungen und Felder der Strata-Zeilen – nur bei Strata sichtbar.</summary>
    private readonly List<Control> strataRows = new();

    // ================================================================== Aufbau Anfrage-Parameter

    // Raster der Parameter: Temperatur und Denken oben, darunter zwei Spalten; Knöpfe unten in der Karte
    private const int PListTop = 108, PButtonsY = 486 - 2 - 14 - 34, PCol2 = 290;

    private void BuildParamArea(Panel f, ToolTip tips)
    {
        const string tempTip = "temperature – Zufall: niedrig (0.2) = sachlich und gleichbleibend, hoch (1.0) = kreativer.\nLeer = Wert vom Programm (Chat, VS Code …) bzw. vom Modell.";
        const string thinkTip = "Denkmodus und Denktiefe (reasoning_effort bzw. enable_thinking). Die Stufen stammen aus der Chat-Vorlage des Modells – " +
                                "nur die gehen, andere Werte lassen manche Modelle mit einem Fehler abbrechen.\n" +
                                "Höhere Stufe = gründlicher, aber langsamer und mehr Token. Standard = was die Vorlage ohne Angabe nimmt.";
        Caption(f, "Temperatur", 14, 14, tempTip);
        pTemp = At(f, Input("", 0), GField, 14, 70, 32);
        tips.SetToolTip(pTemp, tempTip);
        pTemp.TextChanged += (_, _) => ParamsChanged();
        Caption(f, "Denken", 14, 14 + GRowH, thinkTip);
        pThinking = At(f, Dropdown(0), GField, 14 + GRowH, 200);
        pThinking.DropDownWidth = S(300);
        tips.SetToolTip(pThinking, thinkTip);
        pThinking.SelectedIndexChanged += (_, _) => ParamsChanged();
        pThinkHint = Hint(f, "", GField + 208, 14 + GRowH, GInner + 14 - GField - 208);
        At(f, new Panel { BackColor = ThemeColors.Border }, 14, 96, GInner, 1);

        pAdd = At(f, MakeButton("+ Parameter", ThemeColors.Surface), 14, PButtonsY);
        FieldHeight(pAdd);
        tips.SetToolTip(pAdd, "Weiteren Anfrage-Parameter hinzufügen (Top-P, Wiederholungsstrafe, DRY …) – mit Erklärung beim Darüberfahren");
        pAdd.Click += (_, _) => ShowAddMenu();
        pSuggest = At(f, MakeButton("Herstellerwerte übernehmen", ThemeColors.Surface), 14 + 130, PButtonsY);
        FieldHeight(pSuggest);
        tips.SetToolTip(pSuggest, "Empfohlene Werte des Herstellers eintragen (GGUF-Kopf, Modellordner, Strata-Pack oder generation_config.json auf Hugging Face). " +
                                  "Parameter aus der Liste, die der Hersteller angibt, kommen automatisch dazu.");
        pSuggest.Click += async (_, _) => await SuggestAsync();
        pSource = Hint(f, "", 14 + 130 + 220, PButtonsY, GInner + 14 - 364);
        LayoutParams();
    }

    /// <summary>
    /// Hinzugefügte Parameter in festen Spalten: erst links, dann rechts (Katalog-Reihenfolge). Passen nicht alle hinein, rücken die
    /// Zeilen enger zusammen – der Platz der Karte bleibt gleich.
    /// </summary>
    private void LayoutParams()
    {
        foreach (Control c in pRowControls) { paramArea.Controls.Remove(c); c.Dispose(); }
        pRowControls.Clear();
        foreach (ParamRow r in pRows) paramArea.Controls.Remove(r.Box);
        string kind = ParamKind();
        List<ParamRow> rows = pRows.OrderBy(r => r.Def == null ? 999 : Array.IndexOf(RequestParams.All, r.Def)).ToList();
        int space = PButtonsY - 8 - PListTop;
        int perColumn = Math.Max(space / GRowH, (rows.Count + 1) / 2);
        int rowH = Math.Min(GRowH, space / Math.Max(1, perColumn));
        for (int i = 0; i < rows.Count; i++)
        {
            ParamRow r = rows[i];
            int x = 14 + (i / perColumn) * PCol2, y = PListTop + (i % perColumn) * rowH;
            string tip = r.Def != null ? $"{r.Api} – {r.Def.Tip}" : $"{r.Api} – kein bekannter Parameter für {kind}; geht unverändert mit jeder Anfrage mit.";
            var cap = new Label { Text = r.Def?.Label ?? r.Api, AutoSize = false, AutoEllipsis = true, ForeColor = ThemeColors.Dimmed, UseMnemonic = false };
            At(paramArea, cap, x, y + 7, 116, 20);
            paramTips.SetToolTip(cap, tip);
            int boxH = Math.Min(32, rowH - 3);
            r.Box.AutoSize = boxH >= 32;   // enger Abstand: Feld wird flacher statt sich zu überlappen
            At(paramArea, r.Box, x + 120, y, 76, boxH);
            paramTips.SetToolTip(r.Box, tip);
            Button del = At(paramArea, MakeButton("✕", ThemeColors.Surface), x + 202, y, 32, boxH);
            del.AutoSize = false;
            del.Padding = Padding.Empty;
            paramTips.SetToolTip(del, "Parameter entfernen");
            ParamRow row = r;
            del.Click += (_, _) => { pRows.Remove(row); LayoutParams(); row.Box.Dispose(); ParamsChanged(); };
            pRowControls.Add(cap);
            pRowControls.Add(del);
        }
    }

    /// <summary>Engine des angezeigten Modells – bestimmt die Parameter-Namen (z. B. repeat_penalty ↔ repetition_penalty).</summary>
    private string ParamKind() =>
        IsExlCurrent ? "exllamav3" : current is ModelItem { Model.Kind: "Strata" } ? "Strata" : "llama.cpp";

    private TextBox ParamBox(string value)
    {
        TextBox t = Input("", S(76));
        t.Text = value;
        t.TextChanged += (_, _) => ParamsChanged();
        return t;
    }

    /// <summary>Auswahl „+ Parameter“: alle Parameter dieser Engine, die noch fehlen, mit Erklärung als Tooltip.</summary>
    private void ShowAddMenu()
    {
        string kind = ParamKind();
        var menu = new ContextMenuStrip { Renderer = new MenuRenderer(), ShowItemToolTips = true, ShowImageMargin = false, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text };
        foreach (ParamDef d in RequestParams.For(kind).Where(d => pRows.All(r => r.Api != d.Api(kind))))
        {
            var item = new ToolStripMenuItem($"{d.Label}   ({d.Api(kind)})") { ToolTipText = d.Tip };
            ParamDef def = d;
            item.Click += (_, _) => AddParam(def, def.Example);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new ToolStripMenuItem("Alle Parameter sind schon eingetragen") { Enabled = false });
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(pAdd, new Point(0, pAdd.Height));
    }

    private void AddParam(ParamDef d, string value)
    {
        string kind = ParamKind();
        if (d.Api(kind) is not string api) return;
        if (pRows.FirstOrDefault(r => r.Api == api) is ParamRow have) { have.Box.Text = value; return; }
        var row = new ParamRow { Api = api, Def = d };
        row.Box = ParamBox(value);
        pRows.Add(row);
        LayoutParams();
        ParamsChanged();
        row.Box.Focus();
        row.Box.SelectAll();
    }

    /// <summary>Strata (und andere Modelle): Bild und Entladen nach, darunter die Angaben des Presets; bei anderen nur ein Hinweis.</summary>
    private void BuildStrataForm(Panel f, ToolTip tips)
    {
        const string visTip = "Für den Local AI Chat als bildfähig markieren (metadata.vision) – nur, wenn das Preset Bilder versteht.";
        const string ttlTip = "Nach so vielen Minuten ohne Anfrage entlädt llama-swap das Modell. 0 = nie entladen.";
        strataRows.Add(Caption(f, "Bildverständnis", 14, 14, visTip));
        sVision = At(f, Dropdown(0, "aus", "an"), GField, 14);
        FitWidth(sVision, 80);
        tips.SetToolTip(sVision, visTip);
        strataRows.Add(sVision);
        strataRows.Add(Caption(f, "Entladen nach", GCol2Label, 14, ttlTip));
        sTtl = At(f, Number(0, 10000), GCol2Field, 14, 64, 32);
        tips.SetToolTip(sTtl, ttlTip);
        strataRows.Add(sTtl);
        strataRows.Add(Hint(f, "Min.", GCol2Field + 72, 14, GInner + 14 - GCol2Field - 72));
        infoSection = At(f, new Label { Text = "Strata-Preset", AutoSize = true, Font = new Font("Segoe UI Semibold", 11.5f), ForeColor = ThemeColors.Accent }, 14, 62);
        infoTable = At(f, new TableLayoutPanel { AutoSize = true, ColumnCount = 2 }, 14, 92);
        for (int c = 0; c < 2; c++) infoTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        otherText = At(f, new Label { AutoSize = false, ForeColor = ThemeColors.Dimmed, Visible = false }, 14, 14, GInner, 80);
        sName.TextChanged += (_, _) => StrataFormChanged();
        sVision.SelectedIndexChanged += (_, _) => StrataFormChanged();
        sTtl.ValueChanged += (_, _) => StrataFormChanged();
    }

    // ================================================================== Startparameter (llama.cpp)

    /// <summary>Auswahl „+“ neben den Startparametern: die 20 gängigsten Optionen an- und abwählen; das Menü bleibt dabei offen.</summary>
    private void ShowStartMenu(Control anchor)
    {
        var menu = new ContextMenuStrip { Renderer = new MenuRenderer(), ShowItemToolTips = true, ShowCheckMargin = true, ShowImageMargin = false, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text };
        List<string> words = LlamaSettings.Words(additional.Text);
        foreach (StartOption o in StartOptions.All)
        {
            var item = new ToolStripMenuItem($"{o.Label}   ({o.Insert})") { ToolTipText = o.Tip, Checked = StartOptions.Contains(words, o) };
            StartOption option = o;
            item.Click += (_, _) =>
            {
                List<string> w = LlamaSettings.Words(additional.Text);
                bool had = StartOptions.Contains(w, option);
                additional.Text = string.Join(" ", had ? StartOptions.Remove(w, option) : w.Concat(LlamaSettings.Words(option.Insert)));
                item.Checked = !had;
            };
            menu.Items.Add(item);
        }
        menu.Closing += (_, e) => { if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true; };
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    // ================================================================== Parameter ↔ Formular

    /// <summary>Chat-Vorlage des angezeigten Modells auswerten (GGUF-Kopf, EXL3-Ordner, Strata-Pack, FastFlowLM-Modellordner).</summary>
    private ThinkingInfo ThinkingNow()
    {
        thinkingFromCatalog = false;
        if (IsFlmCurrent)
        {
            (ThinkingInfo info, thinkingFromCatalog) = Flm.Thinking(CurrentFlmTag);
            return info;
        }
        return current switch
        {
            ModelItem { IsLlama: true, Info: GgufInfo g } => ChatTemplate.Analyze(g.Template),
            FileItem { Info: GgufInfo g } => ChatTemplate.Analyze(g.Template),
            ModelItem { X: ExlSettings x } => ChatTemplate.Analyze(ChatTemplate.FromFolder(x.FolderPath)),
            ExlFolderItem xf => ChatTemplate.Analyze(ChatTemplate.FromFolder(Path.Combine(Paths.Exl3Models, xf.Folder))),
            ModelItem { Model.Kind: "Strata" } s => ChatTemplate.Analyze(ChatTemplate.FromStrata(Strata.Find(s.Model.StrataPreset))),
            _ => ThinkingInfo.Unknown,
        };
    }

    private static string LevelText(string level) => level switch
    {
        "minimal" => "minimal – kaum",
        "low" => "low – wenig",
        "medium" => "medium – mittel",
        "high" => "high – gründlich",
        "xhigh" => "xhigh – sehr gründlich",
        "max" => "max – maximal",
        _ => level,
    };

    /// <summary>
    /// Auswahl „Denken“ aus der Chat-Vorlage: Standard, Aus (Stufe off/none, sonst enable_thinking = false), An (nur Schalter),
    /// dann die Stufen. Gespeicherte Werte, die nicht in der Vorlage stehen, bleiben wählbar (markiert).
    /// FastFlowLM liest enable_thinking nur bei Qwen3/Qwen3.5 – dort schalten Aus/An über reasoning_effort (none bzw. medium).
    /// </summary>
    private void FillThinking(string effort, string think)
    {
        bool flm = IsFlmCurrent;
        ThinkChoice Off() => flm ? new ThinkChoice("Aus", RequestParams.Effort, "none") : new ThinkChoice("Aus", RequestParams.Thinking, "false");
        ThinkChoice On() => flm ? new ThinkChoice("An", RequestParams.Effort, "medium") : new ThinkChoice("An", RequestParams.Thinking, "true");
        var c = new List<ThinkChoice>();
        string std = thinking.Default != null ? $"Standard ({thinking.Default})" : "Standard";
        c.Add(new ThinkChoice(std, null, null));
        if (!thinking.Known)
        {
            c.Add(On());
            c.Add(Off());
        }
        else if (thinking.Thinks)
        {
            if (thinking.OffLevel is string off) c.Add(new ThinkChoice("Aus", RequestParams.Effort, off));
            else if (thinking.Switch) c.Add(Off());
            if (thinking.Levels.Count == 0 && thinking.Switch) c.Add(On());
            foreach (string l in thinking.Levels.Where(l => l != thinking.OffLevel))
                c.Add(new ThinkChoice(LevelText(l), RequestParams.Effort, l));
        }
        if (effort.Length > 0 && !c.Any(x => x.Key == RequestParams.Effort && x.Value == effort))
            c.Add(new ThinkChoice($"{effort} (gespeichert, nicht in der Vorlage)", RequestParams.Effort, effort));
        if (think.Length > 0 && !c.Any(x => x.Key == RequestParams.Thinking && x.Value == think))
            c.Add(new ThinkChoice(think == "false" ? "Aus (gespeichert)" : $"An (gespeichert: {think})", RequestParams.Thinking, think));
        thinkChoices = c;
        pThinking.Items.Clear();
        foreach (ThinkChoice x in c) pThinking.Items.Add(x.Text);
        int sel = effort.Length > 0 ? c.FindIndex(x => x.Key == RequestParams.Effort && x.Value == effort)
                : think.Length > 0 ? c.FindIndex(x => x.Key == RequestParams.Thinking && x.Value == think) : 0;
        pThinking.SelectedIndex = Math.Max(0, sel);
        pThinking.Enabled = c.Count > 1;
        FitWidth(pThinking, 250);
        pThinkHint.Left = pThinking.Right + S(8);
        pThinkHint.Width = S(GInner + 14) - pThinkHint.Left;
        pThinkHint.Text = !thinking.Known ? "Chat-Vorlage nicht gefunden"
            : !thinking.Thinks ? (thinkingFromCatalog ? "kein Denkmodus (laut Katalog)" : "kein Denkmodus")
            : thinkingFromCatalog ? "Schalter laut Katalog (Modell nicht geladen)"
            : thinking.Levels.Count > 0 ? "Stufen aus der Chat-Vorlage" : "Schalter aus der Chat-Vorlage";
    }

    private void FillParams(IReadOnlyList<KeyValuePair<string, string>> p, bool canSuggest)
    {
        string Get(string k) => p.FirstOrDefault(x => x.Key == k).Value ?? "";
        thinking = ThinkingNow();
        string kind = ParamKind();
        pTemp.Text = Get(RequestParams.Temperature);
        FillThinking(Get(RequestParams.Effort), Get(RequestParams.Thinking));
        List<ParamRow> old = pRows.ToList();
        pRows.Clear();
        foreach (var (key, value) in p)
        {
            if (key is RequestParams.Temperature or RequestParams.Effort or RequestParams.Thinking) continue;
            pRows.Add(new ParamRow { Api = key, Def = RequestParams.ByApi(kind, key), Box = ParamBox(value) });
        }
        LayoutParams();
        foreach (ParamRow r in old) r.Box.Dispose();
        pSuggest.Enabled = canSuggest;
        pSource.Text = canSuggest ? "" : "keine Herkunft bekannt";
        paramsAvailable = true;
    }

    /// <summary>Formular → Parameter; Fehler (keine Zahl, leeres Feld) kommen in errors.</summary>
    private List<KeyValuePair<string, string>> ReadParamsForm(List<string>? errors = null)
    {
        var p = new List<KeyValuePair<string, string>>();
        static bool IsNumber(string v) => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
        string temp = pTemp.Text.Trim().Replace(',', '.');
        if (temp.Length > 0)
        {
            if (!IsNumber(temp)) errors?.Add($"Temperatur: „{pTemp.Text.Trim()}“ ist keine Zahl");
            p.Add(new(RequestParams.Temperature, temp));
        }
        if (pThinking.SelectedIndex >= 0 && pThinking.SelectedIndex < thinkChoices.Count && thinkChoices[pThinking.SelectedIndex] is { Key: string k, Value: string v })
            p.Add(new(k, v));
        foreach (ParamRow r in pRows)
        {
            string value = r.Box.Text.Trim();
            string label = r.Def?.Label ?? r.Api;
            if (r.Def != null) value = value.Replace(',', '.');
            if (value.Length == 0) { errors?.Add($"{label}: bitte einen Wert eintragen oder mit ✕ entfernen"); continue; }
            if (r.Def != null && !IsNumber(value)) errors?.Add($"{label}: „{r.Box.Text.Trim()}“ ist keine Zahl");
            p.Add(new(r.Api, value.Trim('"')));
        }
        return p;
    }

    private void ParamsChanged()
    {
        if (filling) return;
        List<KeyValuePair<string, string>> p = ReadParamsForm();
        if (IsExlCurrent && xEdited != null) { xEdited.Params = p; ExlFormChanged(); }
        else if (edited != null) { edited.Params = p; FormChanged(); }
        else if (sEdited != null) { sEdited.Params = p; StrataFormChanged(); }
    }

    /// <summary>
    /// Herstellerwerte: GGUF-Kopf bzw. Modellordner (EXL3, Strata-Pack), sonst generation_config.json auf Hugging Face (Repo, dann
    /// Basismodell). Temperatur ins feste Feld, alles aus der Liste als Zeile (fehlende kommen dazu).
    /// </summary>
    private async Task SuggestAsync()
    {
        Item? target = current;
        Dictionary<string, string> values = new();
        string? source = null;
        if (target is ModelItem { IsLlama: true, Info: GgufInfo info } && info.Sampling.Count > 0) { values = info.Sampling; source = "GGUF-Kopf"; }
        else if (target is FileItem { Info: GgufInfo fi } && fi.Sampling.Count > 0) { values = fi.Sampling; source = "GGUF-Kopf"; }
        else if (target is ModelItem { X: ExlSettings x } && SamplingDefaults.FromFolder(x.FolderPath) is { Count: > 0 } xv) { values = xv; source = "generation_config.json im Modellordner"; }
        else if (target is ExlFolderItem xf && SamplingDefaults.FromFolder(Path.Combine(Paths.Exl3Models, xf.Folder)) is { Count: > 0 } xfv) { values = xfv; source = "generation_config.json im Modellordner"; }
        else if (target is ModelItem { Model.Kind: "Strata" } sm
                 && ChatTemplate.StrataFolders(Strata.Find(sm.Model.StrataPreset)).Select(SamplingDefaults.FromFolder).FirstOrDefault(v => v.Count > 0) is { } sv)
        { values = sv; source = "generation_config.json im Strata-Pack"; }
        else if (IsFlmCurrent && Flm.FolderOf(CurrentFlmTag) is string ff && SamplingDefaults.FromFolder(ff) is { Count: > 0 } fv)
        { values = fv; source = "generation_config.json im Modellordner"; }
        else if ((IsFlmCurrent ? Flm.RepoOf(CurrentFlmTag) : (target as ModelItem)?.Origin) is string repo)
        {
            suggestCts?.Cancel();
            suggestCts = new CancellationTokenSource();
            pSuggest.Enabled = false;
            pSource.Text = "frage Hugging Face …";
            try
            {
                (values, string? from) = await SamplingDefaults.FromHfAsync(repo, suggestCts.Token);
                if (from != null) source = "Hugging Face " + from;
            }
            catch (OperationCanceledException) { return; }
            finally { if (!IsDisposed) pSuggest.Enabled = true; }
        }
        if (IsDisposed || current != target) return;
        if (values.Count == 0) { pSource.Text = "keine Herstellerwerte gefunden"; return; }

        string kind = ParamKind();
        int added = 0;
        filling = true;
        try
        {
            foreach (var (key, value) in values)
            {
                if (key == RequestParams.Temperature) { pTemp.Text = value; continue; }
                if (RequestParams.ByKey(key) is not ParamDef d || d.Api(kind) is not string api) continue;   // kennt diese Engine nicht
                if (pRows.FirstOrDefault(r => r.Api == api) is ParamRow have) { have.Box.Text = value; continue; }
                pRows.Add(new ParamRow { Api = api, Def = d, Box = ParamBox(value) });
                added++;
            }
        }
        finally { filling = false; }
        if (added > 0) LayoutParams();
        ParamsChanged();
        pSource.Text = "aus " + source;
    }

    /// <summary>Herstellerwerte für Strata: generation_config.json im Pack vorhanden?</summary>
    private static bool StrataCanSuggest(ModelItem m) =>
        ChatTemplate.StrataFolders(Strata.Find(m.Model.StrataPreset)).Any(f => File.Exists(Path.Combine(f, "generation_config.json")));

    // ================================================================== Strata bearbeiten

    private void FillStrata(ModelItem m)
    {
        List<string> block = m.Block ?? ConfigFile.Block(m.Model.Id) ?? new();
        sEdited = new StrataEdit
        {
            Name = ModelBlock.ReadName(block), Ttl = ModelBlock.ReadTtl(block), Vision = ModelBlock.ReadVision(block),
            Params = ModelBlock.ReadParams(block),
        };
        sName.Text = ModelBlock.WithoutPrefix(sEdited.Name);
        sTtl.Value = Math.Clamp(sEdited.Ttl / 60, 0, 10000);
        sVision.SelectedIndex = sEdited.Vision ? 1 : 0;
        FillParams(sEdited.Params, StrataCanSuggest(m));
    }

    private void StrataFormChanged()
    {
        if (filling || sEdited == null) return;
        sEdited.Name = ModelBlock.WithPrefix(IsFlmCurrent ? Flm.PrefixKind(CurrentFlmTag) : "Strata", sName.Text);
        sEdited.Ttl = (int)sTtl.Value * 60;
        sEdited.Vision = sVision.SelectedIndex == 1;
        changed = true;
        save.Enabled = true;
        discard.Enabled = true;
        alias.Enabled = false;
    }

    private async Task SaveStrataAsync()
    {
        if (sEdited == null || current is not ModelItem mp) return;
        if (ModelBlock.WithoutPrefix(sEdited.Name).Length == 0) { Status("Bitte einen Namen angeben.", ThemeColors.Red); return; }
        if (!ParamsValid()) return;
        save.Enabled = false;
        try
        {
            List<string> b = ConfigFile.Block(mp.Model.Id) ?? throw new Exception($"Modell {mp.Model.Id} steht nicht in config.yaml.");
            ModelBlock.SetCommon(b, sEdited.Name, sEdited.Ttl, sEdited.Vision);
            ModelBlock.SetParams(b, sEdited.Params);
            ConfigFile.ReplaceBlock(mp.Model.Id, b, null);
            changed = false;
            Status("Gespeichert – llama-swap startet neu …", ThemeColors.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: mp.Model.Id);
            if (restarted) Status("Gespeichert. llama-swap ist neu gestartet.", ThemeColors.Green);
            else Status("Gespeichert." + RestartDeferred, ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); save.Enabled = true; }
    }

    /// <summary>Vor dem Speichern: „Weitere“ und Zahlenfelder prüfen; bei Fehlern Meldung und false.</summary>
    private bool ParamsValid()
    {
        if (!paramArea.Visible) return true;
        var errors = new List<string>();
        ReadParamsForm(errors);
        if (errors.Count == 0) return true;
        Status("Anfrage-Parameter: " + string.Join(" · ", errors), ThemeColors.Red);
        return false;
    }

    // ================================================================== Aliase

    /// <summary>Alias des gewählten (gespeicherten) Modells anlegen: Dialog für Name und ID, Block kopieren, llama-swap neu starten.</summary>
    private async Task CreateAliasAsync()
    {
        if (current is not ModelItem mp || ModelBlock.Prefix(mp.Model.Kind) is not string prefix) return;
        if (changed) { Status("Erst speichern oder verwerfen – der Alias wird vom gespeicherten Stand kopiert.", ThemeColors.Yellow); return; }
        List<string>? block = ConfigFile.Block(mp.Model.Id);
        if (block == null) { Status($"Modell {mp.Model.Id} steht nicht in config.yaml.", ThemeColors.Red); return; }
        HashSet<string> ids = ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig));
        string baseId = ModelBlock.AliasOf(block) ?? mp.Model.Id;
        using var d = new AliasDialog(prefix, mp.Name, baseId, ids, Icon!);
        if (d.ShowDialog(this) != DialogResult.OK || d.Id == null || d.AliasName == null) return;
        alias.Enabled = false;
        try
        {
            ConfigFile.InsertAfter(mp.Model.Id, d.Id, ModelBlock.AliasBlock(block, baseId, d.Id, d.AliasName));
            Status($"Alias „{d.AliasName}“ angelegt – llama-swap startet neu …", ThemeColors.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: d.Id);
            Status($"Alias „{d.AliasName}“ ({d.Id}) angelegt. Jetzt hier die Einstellungen ändern und speichern." + (restarted ? "" : RestartDeferred),
                   restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); }
        finally { if (!IsDisposed) alias.Enabled = true; }
    }

    /// <summary>
    /// Vor dem Entfernen: hat das Modell Aliase, fragen, ob sie mitgehen. null = abgebrochen, sonst die IDs, die mit entfernt werden.
    /// </summary>
    private List<string>? AskAliases(ModelItem mp)
    {
        List<string> aliases = ConfigFile.AliasesOf(mp.Model.Id);
        if (aliases.Count == 0) return new();
        DialogResult r = MessageBox.Show(this,
            $"„{mp.Name}“ hat {aliases.Count} Alias(e):\n" + string.Join("\n", aliases.Select(a => "  • " + a)) +
            "\n\nAliase mit entfernen?\n\nJa = Modell und Aliase   ·   Nein = nur das Modell (Aliase bleiben als eigene Einträge)",
            Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        return r switch { DialogResult.Yes => aliases, DialogResult.No => new(), _ => null };
    }

    /// <summary>Listeneinträge einer Gruppe: Grundmodelle nach Namen, ihre Aliase direkt darunter.</summary>
    private static IEnumerable<ModelItem> WithAliases(IEnumerable<ModelItem> items)
    {
        var all = items.ToList();
        var ids = all.Select(p => p.Model.Id).ToHashSet();
        var roots = all.Where(p => p.AliasOf == null || !ids.Contains(p.AliasOf)).OrderBy(p => ModelBlock.WithoutPrefix(p.Name), StringComparer.CurrentCultureIgnoreCase);
        foreach (ModelItem r in roots)
        {
            yield return r;
            foreach (ModelItem a in all.Where(p => p.AliasOf == r.Model.Id && p != r).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
                yield return a;
        }
    }
}
