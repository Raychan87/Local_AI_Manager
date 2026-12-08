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
        const string nameTip = "Anzeigename im Chat und in VS Code; dort steht automatisch die Engine davor, z. B. [llama.cpp]. Hier zeigt sie der Reiter links.";
        const string idTip = "Unter dieser ID sprechen VS Code, der Chat und andere Programme das Modell an (Feld „model“ der API). Der Name ist nur die Anzeige – Umbenennen ändert die ID nicht.";
        Caption(model, "Name", 14, 12, nameTip);
        Caption(model, "ID (für die API)", 14, 50, idTip);
        TextBox NameBox()
        {
            TextBox t = At(model, Input("Anzeigename", 0), GField, 12, GInner - GField + 14, 32);
            tips.SetToolTip(t, nameTip);
            return t;
        }
        (TextBox Box, Button Copy) IdBox()
        {
            TextBox t = At(model, Input("", 0), GField, 50, GInner - GField + 14 - 104, 32);
            t.ReadOnly = true;
            t.ForeColor = ThemeColors.Dimmed;
            tips.SetToolTip(t, idTip);
            Button b = At(model, FieldButton("Kopieren", t), GLW - 14 - 96, 50, 96, 32);
            b.Click += (_, _) => { if (t.Text.Length > 0 && !t.Text.StartsWith('(')) Clipboard.SetText(t.Text); };
            tips.SetToolTip(b, "ID in die Zwischenablage kopieren");
            return (t, b);
        }
        name = NameBox();
        (idField, idCopy) = IdBox();
        xName = NameBox();
        (xId, xIdCopy) = IdBox();
        sName = NameBox();
        (infoId, sIdCopy) = IdBox();

        // ---------------- Reiter
        tabSettings = At(d, MakeButton("Einstellungen", ThemeColors.Surface), 0, GTabsY, 180, 34);
        tabParams = At(d, MakeButton("Anfrage-Parameter", ThemeColors.Surface), 188, GTabsY, 180, 34);
        foreach (Button b in new[] { tabSettings, tabParams }) { b.AutoSize = false; b.Padding = Padding.Empty; }
        tips.SetToolTip(tabSettings, "Wie das Modell startet: Betriebsart, Kontext, Bild, Startparameter …");
        tips.SetToolTip(tabParams, "Was bei jeder Anfrage mitgeht: Temperatur, Denken, Sampling – gilt im Chat, in VS Code und über die API");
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
        CardTitle(memCard, "Speicherbedarf");
        gpuText = At(memCard, new Label { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.TopRight, ForeColor = ThemeColors.Dimmed }, 150, 14, GRW - 164, 20);
        bar = At(memCard, new MemoryBar(), 14, 44, GRW - 28, 140);
        tips.SetToolTip(bar, "Geschätzter Bedarf aus dem Modellkopf (± 10 %). Senkrechter Strich = Größe von VRAM bzw. RAM, gestrichelt = jetzt frei. " +
                             "Gelbes Dreieck = mit „Testen“ gemessen. 0,8 GB VRAM und 4 GB RAM bleiben für Windows frei.");
        vramText = At(memCard, new Label { AutoSize = false, UseMnemonic = false }, 14, 190, GRW - 28, 60);
        tips.SetToolTip(vramText, "Schätzung aus dem Modellkopf (± 10 %); 0,8 GB VRAM und 4 GB RAM bleiben für Windows frei.");
        fit = At(memCard, MakeButton("Passend einstellen", ThemeColors.Surface), 14, 300 - 14 - 32);
        FieldHeight(fit);
        tips.SetToolTip(fit, "Betriebsart, Schichten und MoE-Experten so wählen, dass das Modell mit diesem Kontext in die Grafikkarte passt");

        // ---------------- Test
        var testCard = At(d, new Card(), GRX, GCardTop + 312, GRW, GCardBottom - GCardTop - 312);
        testArea = testCard;
        BuildTestArea(testCard);

        // ---------------- Knöpfe und Meldung (eine Zeile, Meldung rechts daneben, höchstens zwei Zeilen)
        save = MakeButton("Speichern", ThemeColors.AccentDark);
        discard = MakeButton("Verwerfen", ThemeColors.Surface);
        measure = MakeButton("Testen", ThemeColors.Surface);
        tips.SetToolTip(measure, "Startet das Modell mit den angezeigten Einstellungen (auch ungespeichert), misst VRAM und RAM und das Tempo " +
                                 $"bei {ModelTest.PromptTarget / 1024}k Prompt + {ModelTest.GenTokens} Token Antwort, bei schnellen Modellen auch {LongRunLabel}. " +
                                 "Vorher werden alle Modelle entladen.");
        alias = MakeButton("Alias anlegen …", ThemeColors.Surface);
        tips.SetToolTip(alias, "Kopie dieses Modells mit eigenem Namen, eigener ID und eigenen Einstellungen (z. B. andere Temperatur) – erscheint im Chat und in VS Code als eigenes Modell");
        tune = MakeButton("Optimieren …", ThemeColors.Surface);
        tips.SetToolTip(tune, "Strata sucht die schnellsten Einstellungen für diesen PC (strata tune auto) und speichert sie beim Preset");
        tune.Visible = false;
        remove = MakeButton("Entfernen …", ThemeColors.Red);
        tips.SetToolTip(save, "Speichern (Strg+S) – llama-swap startet danach neu");
        tips.SetToolTip(discard, "Änderungen verwerfen und den gespeicherten Stand anzeigen");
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
        Caption(f, "Läuft auf", 14, 23, "Wo das Modell läuft – unter jedem Feld steht, ob es mit diesem Kontext und KV-Cache dafür geeignet ist.");
        placement = At(f, new PlacementSwitch(), GField, 14, GInner - GField + 14, 50);
        tips.SetToolTip(placement, "Nur VRAM = alles auf der Grafikkarte (am schnellsten). RAM + VRAM = ein Teil im Arbeitsspeicher (bei MoE die Experten). " +
                                   "Nur CPU = ganz auf dem Prozessor. Ein Klick stellt die ideale Aufteilung ein; feinjustieren mit den Feldern darunter.");
        int y1 = 78;

        // Zeile 1: GPU-Schichten | MoE im RAM
        const string layersTip = "Wie viele Schichten des Modells auf der Grafikkarte liegen (-ngl). Der Rest rechnet der Prozessor – langsamer. Einstellbar bei „RAM + VRAM“.";
        const string moeTip = "MoE-Modelle: Experten-Gewichte der ersten N Schichten bleiben im Arbeitsspeicher (--n-cpu-moe) – spart viel VRAM, kostet etwas Tempo.";
        Caption(f, "GPU-Schichten", 14, y1, layersTip);
        layers = At(f, Number(0, 999), GField, y1, 64, 32);
        tips.SetToolTip(layers, layersTip);
        layersHint = Hint(f, "", GField, y1, GCol2Label - GField - 8);
        moeLabel = Caption(f, "MoE im RAM", GCol2Label, y1, moeTip);
        cpuMoe = At(f, Number(0, 999), GCol2Field, y1, 64, 32);
        tips.SetToolTip(cpuMoe, moeTip);
        moeHint = Hint(f, "Schichten", GCol2Field, y1, GInner + 14 - GCol2Field);

        // Zeile 2: Kontext | KV-Cache
        int y2 = y1 + GRowH;
        const string ctxTip = "Wie viel Text das Modell auf einmal sieht (Eingabe + Antwort), in Token. Mehr Kontext braucht mehr Speicher. Eigene Werte: z. B. 40k oder 40960.";
        const string cacheTip = "Speicherformat des Kontexts (KV-Cache): f16 = genau, groß · q8_0 = halb so groß, kaum Unterschied (empfohlen) · q4_0 = klein, etwas ungenauer.";
        Caption(f, "Kontext", 14, y2, ctxTip);
        context = At(f, new ThemedComboBox { DropDownStyle = ComboBoxStyle.DropDown, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text }, GField, y2, 84);
        tips.SetToolTip(context, ctxTip);
        contextHint = Hint(f, "", GField + 90, y2, GCol2Label - GField - 98);
        Caption(f, "KV-Cache", GCol2Label, y2, cacheTip);
        cacheType = At(f, Dropdown(0, "f16", "q8_0", "q4_0"), GCol2Field, y2);
        FitWidth(cacheType, 130);
        tips.SetToolTip(cacheType, cacheTip);

        // Zeile 3: Flash Attention | CPU-Threads
        int y3 = y2 + GRowH;
        const string flashTip = "Flash Attention: schnellere, sparsamere Berechnung des Kontexts. an = immer, aus = nie, auto = llama.cpp entscheidet. Für q8_0/q4_0-Cache nötig.";
        const string threadsTip = "Prozessor-Threads für die Berechnung auf der CPU (-t). 0 = llama.cpp wählt selbst (meist am besten).";
        Caption(f, "Flash Attention", 14, y3, flashTip);
        flash = At(f, Dropdown(0, "an", "aus", "auto"), GField, y3);
        FitWidth(flash, 100);
        tips.SetToolTip(flash, flashTip);
        Caption(f, "CPU-Threads", GCol2Label, y3, threadsTip);
        threads = At(f, Number(0, 256), GCol2Field, y3, 64, 32);
        tips.SetToolTip(threads, threadsTip);
        Hint(f, "0 = auto", GCol2Field + 72, y3, GInner + 14 - GCol2Field - 72);

        // Zeile 4: Bildverständnis
        int y4 = y3 + GRowH;
        const string mmTip = "mmproj-Datei (Bild-Encoder) – ohne sie versteht llama.cpp keine Bilder. Sie muss zum Modell passen.";
        Caption(f, "Bildverständnis", 14, y4, mmTip);
        mmproj = At(f, Dropdown(0), GField, y4, 260);
        mmproj.DropDownWidth = S(560);
        tips.SetToolTip(mmproj, mmTip);
        mmprojLoad = At(f, MakeButton("von HF laden", ThemeColors.Surface), GField + 268, y4);
        FieldHeight(mmprojLoad);
        mmprojLoad.Visible = false;
        tips.SetToolTip(mmprojLoad, "Die passende mmproj-Datei aus dem Hugging-Face-Repo des Modells laden");

        // Zeile 5: Entladen nach
        int y5 = y4 + GRowH;
        const string ttlTip = "Nach so vielen Minuten ohne Anfrage entlädt llama-swap das Modell und gibt den Speicher frei. 0 = nie entladen.";
        Caption(f, "Entladen nach", 14, y5, ttlTip);
        ttl = At(f, Number(0, 10000), GField, y5, 64, 32);
        tips.SetToolTip(ttl, ttlTip);
        Hint(f, "Min. ohne Anfrage (0 = nie)", GField + 72, y5, 220);

        // Zeile 6: Startparameter (mehrzeilig, bricht um) + „+“
        int y6 = y5 + GRowH;
        const string moreTip = "Weitere Startparameter für llama-server, durch Leerzeichen getrennt. „+“ zeigt die 20 gängigsten mit Erklärung; " +
                               "alle Optionen: Tools\\llama.cpp\\llama-server --help";
        Caption(f, "Startparameter", 14, y6, moreTip);
        additional = At(f, Input("leer = Standard", 0), GField, y6, GInner + 14 - GField - 40, 64);
        additional.Multiline = true;
        additional.WordWrap = true;
        additional.Height = S(64);
        tips.SetToolTip(additional, moreTip);
        var startPlus = At(f, MakeButton("+", ThemeColors.Surface), GInner + 14 - 32, y6, 32, 32);
        startPlus.AutoSize = false;
        startPlus.Padding = Padding.Empty;
        tips.SetToolTip(startPlus, "Gängige Startoptionen an- und abwählen (mit Erklärung beim Darüberfahren)");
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
