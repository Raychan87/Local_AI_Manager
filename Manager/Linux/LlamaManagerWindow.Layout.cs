using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace Local_KI_Manager;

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

    // ================================================================== Bausteine

    private static T At<T>(Panel parent, T c, double x, double y, double w = 0, double h = 0) where T : Control
    {
        Canvas.SetLeft(c, x);
        Canvas.SetTop(c, y);
        if (w > 0) c.Width = w;
        if (h > 0) c.Height = h;
        parent.Children.Add(c);
        return c;
    }

    private static T At<T>(Card card, T c, double x, double y, double w = 0, double h = 0) where T : Control => At(card.Inner, c, x, y, w, h);

    private static void Move(Control c, double x, double? w = null)
    {
        Canvas.SetLeft(c, x);
        if (w is double width) c.Width = Math.Max(0, width);
    }

    private static TextBlock Label(string text = "", string color = K.Text, double? size = null, bool bold = false, bool trim = false)
    {
        var t = new TextBlock { Text = text, TextWrapping = trim ? TextWrapping.NoWrap : TextWrapping.Wrap };
        if (trim) t.TextTrimming = TextTrimming.CharacterEllipsis;
        if (size is double s) t.FontSize = s;
        if (bold) t.FontWeight = FontWeight.SemiBold;
        return t.Fg(color);
    }

    private static void Tip(Control c, string? tip) => ToolTip.SetTip(c, string.IsNullOrEmpty(tip) ? null : tip);

    /// <summary>Beschriftung links vom Feld (senkrecht mittig zu einem 32 px hohen Feld in Zeile y).</summary>
    private static TextBlock Caption(Panel parent, string text, double x, double y, string? tip = null)
    {
        TextBlock l = At(parent, Label(text, K.Dimmed), x, y + 7);
        Tip(l, tip);
        return l;
    }

    /// <summary>Kurzer Hinweis hinter einem Feld, feste Breite, zu lange Texte enden mit „…“ (ganz im Tooltip).</summary>
    private static TextBlock Hint(Panel parent, string text, double x, double y, double w)
    {
        TextBlock l = Label(text, K.Dimmed, trim: true);
        l.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Tip(l, l.Text); };
        Tip(l, text);
        return At(parent, l, x, y + 7, w, 20);
    }

    private static TextBlock CardTitle(Card parent, string text) =>
        At(parent, Label(text, K.Accent, 15, bold: true), 14, 10);

    private static TextBlock SectionLabel(string text) => Label(text, K.Accent, 15, bold: true);

    private static TextBox Input(string hint, double width = 0)
    {
        var t = new TextBox { PlaceholderText = hint, MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        if (width > 0) t.Width = width;
        return t;
    }

    private static ComboBox Dropdown(double width, params string[] entries)
    {
        var c = new ComboBox { MinHeight = 32, Height = 32 };
        if (width > 0) c.Width = width;
        foreach (string e in entries) c.Items.Add(e);
        if (entries.Length > 0) c.SelectedIndex = 0;
        return c;
    }

    /// <summary>Kontext: Auswahl mit eigenen Werten (z. B. 40k).</summary>
    private static ComboBox EditableDropdown(double width) => new() { IsEditable = true, Width = width, MinHeight = 32, Height = 32 };

    /// <summary>Zahlenfeld (ohne Pfeilknöpfe: Pfeiltasten und Mausrad), so hoch wie Knöpfe.</summary>
    private static NumericUpDown Number(int min, int max) => new()
    {
        Minimum = min, Maximum = max, Increment = 1, Value = min, FormatString = "0", ShowButtonSpinner = false,
        ParsingNumberStyle = System.Globalization.NumberStyles.Integer, MinHeight = 32, Height = 32,
        VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Right,
    };

    private static int Val(NumericUpDown n) => (int)(n.Value ?? 0);

    private static int Max(NumericUpDown n) => (int)n.Maximum;

    /// <summary>Knopf in den Farben der Windows-Fassung: Surface (normal), AccentDark (Hauptaktion) oder Red (Entfernen).</summary>
    private static Button MakeButton(string text, string color = K.Surface)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 3), VerticalContentAlignment = VerticalAlignment.Center };
        if (color == K.AccentDark) b.Classes.Add("accent");
        if (color == K.Red)
        {
            b.Bg(K.Red);
            b.Foreground = Brushes.White;
        }
        return b;
    }

    private static string ButtonText(Button b) => b.Content as string ?? "";

    private static Border Chip(string text, string color, string? tip = null)
    {
        var chip = new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 6, 6),
            Child = Label(text, color, trim: true),
        }.Bg(K.Surface);
        Tip(chip, tip);
        return chip;
    }

    /// <summary>Auswahlfeld so breit wie sein längster Eintrag (höchstens max Pixel).</summary>
    private static void FitWidth(ComboBox c, int max)
    {
        double w = 0;
        foreach (object? o in c.Items) w = Math.Max(w, Draw.Width(o?.ToString() ?? ""));
        c.Width = Math.Min(max, Math.Max(70, w + 48));
    }

    private static string Gb(long b) => $"{b / 1073741824.0:0.0} GB";

    private static void Open(string url) => Shell.Open(url);

    /// <summary>Einträge einer Liste, die selbst gezeichnet werden; Tag = Datenobjekt.</summary>
    private static ListBoxItem Row(object tag, double height, Action<DrawingContext, Rect> draw, bool enabled = true) => new()
    {
        Tag = tag, Content = new DrawnRow(height, draw), Padding = new Thickness(0), MinHeight = 0, IsEnabled = enabled,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };

    private static object? Selected(ListBox l) => (l.SelectedItem as ListBoxItem)?.Tag;

    private static IEnumerable<object?> Tags(ListBox l) => l.Items.OfType<ListBoxItem>().Select(i => i.Tag);

    private static void Select(ListBox l, object? tag)
    {
        int i = Tags(l).ToList().IndexOf(tag);
        l.SelectedIndex = i;
        if (i >= 0) l.ScrollIntoView(i);
    }

    private static void Redraw(ListBox l)
    {
        foreach (ListBoxItem i in l.Items.OfType<ListBoxItem>()) (i.Content as Control)?.InvalidateVisual();
    }

    private static ListBox List() => new ListBox { BorderThickness = new Thickness(0) }.Bg(K.Surface);

    private async Task CopyAsync(string text)
    {
        if (text.Length == 0 || Clipboard == null) return;
        try { await Clipboard.SetTextAsync(text); } catch { }
    }

    // ---------------- Meldungen (Avalonia hat kein MessageBox: eigenes Fenster, modal zu diesem)

    private Task<int> Dialog(string text, HintKind kind, int defaultButton, params string[] buttons) =>
        MessageWindow.ShowAsync("Local KI Manager – Modelle", text, kind, buttons, defaultButton, owner: this);

    private async Task<bool> YesNo(string text, HintKind kind = HintKind.Info) => await Dialog(text, kind, 1, "Nein", "Ja") == 1;

    private async Task<bool> OkCancel(string text, HintKind kind = HintKind.Info) => await Dialog(text, kind, 1, "Abbrechen", "OK") == 1;

    /// <summary>Ja / Nein / Abbrechen: true = Ja, false = Nein, null = abgebrochen.</summary>
    private async Task<bool?> YesNoCancel(string text, HintKind kind = HintKind.Warning) =>
        await Dialog(text, kind, 2, "Abbrechen", "Nein", "Ja") switch { 2 => true, 1 => false, _ => null };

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
        const string nameTip = "Anzeigename im Chat und in VS Code; dort steht automatisch die Engine davor, z. B. [llama.cpp]. Hier zeigt sie der Reiter links.";
        const string idTip = "Unter dieser ID sprechen VS Code, der Chat und andere Programme das Modell an (Feld „model“ der API). Der Name ist nur die Anzeige – Umbenennen ändert die ID nicht.";
        Caption(model.Inner, "Name", 14, 12, nameTip);
        Caption(model.Inner, "ID (für die API)", 14, 50, idTip);
        TextBox NameBox()
        {
            TextBox t = At(model, Input("Anzeigename"), GField, 12, GInner - GField + 14, 32);
            Tip(t, nameTip);
            return t;
        }
        (TextBox Box, Button Copy) IdBox()
        {
            TextBox t = At(model, Input(""), GField, 50, GInner - GField + 14 - 104, 32);
            t.IsReadOnly = true;
            t.Fg(K.Dimmed);
            Tip(t, idTip);
            Button b = At(model, MakeButton("Kopieren"), GLW - 14 - 96, 50, 96, 32);
            b.Click += (_, _) => { string s = t.Text ?? ""; if (s.Length > 0 && !s.StartsWith('(')) _ = CopyAsync(s); };
            Tip(b, "ID in die Zwischenablage kopieren");
            return (t, b);
        }
        name = NameBox();
        (idField, idCopy) = IdBox();
        xName = NameBox();
        (xId, xIdCopy) = IdBox();
        sName = NameBox();
        (infoId, sIdCopy) = IdBox();

        // ---------------- Reiter
        tabSettings = At(d, MakeButton("Einstellungen"), 0, GTabsY, 180, 34);
        tabParams = At(d, MakeButton("Anfrage-Parameter"), 188, GTabsY, 180, 34);
        Tip(tabSettings, "Wie das Modell startet: Betriebsart, Kontext, Bild, Startparameter …");
        Tip(tabParams, "Was bei jeder Anfrage mitgeht: Temperatur, Denken, Sampling – gilt im Chat, in VS Code und über die API");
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
        paramArea = FormPanel();
        BuildParamArea(paramArea);

        // ---------------- Speicherbedarf
        memCard = At(d, new Card(), GRX, GCardTop, GRW, 300);
        CardTitle(memCard, "Speicherbedarf");
        gpuText = At(memCard, Label("", K.Dimmed, trim: true), 150, 14, GRW - 164, 20);
        gpuText.TextAlignment = TextAlignment.Right;
        bar = At(memCard, new MemoryBar(), 14, 44, GRW - 28, 140);
        Tip(bar, "Geschätzter Bedarf aus dem Modellkopf (± 10 %). Senkrechter Strich = Größe von VRAM bzw. RAM, gestrichelt = jetzt frei. " +
                 "Gelbes Dreieck = mit „Testen“ gemessen. 0,8 GB VRAM und 4 GB RAM bleiben für das System frei.");
        vramText = At(memCard, Label(), 14, 190, GRW - 28, 60);
        Tip(vramText, "Schätzung aus dem Modellkopf (± 10 %); 0,8 GB VRAM und 4 GB RAM bleiben für das System frei.");
        fit = At(memCard, MakeButton("Passend einstellen"), 14, 300 - 14 - 32 - 2, 0, 32);
        Tip(fit, "Betriebsart, Schichten und MoE-Experten so wählen, dass das Modell mit diesem Kontext in die Grafikkarte passt");

        // ---------------- Test
        var testCard = At(d, new Card(), GRX, GCardTop + 312, GRW, GCardBottom - GCardTop - 312);
        BuildTestArea(testCard);

        // ---------------- Knöpfe und Meldung (eine Zeile, Meldung rechts daneben, höchstens zwei Zeilen)
        save = MakeButton("Speichern", K.AccentDark);
        discard = MakeButton("Verwerfen");
        measure = MakeButton("Testen");
        Tip(measure, "Startet das Modell mit den angezeigten Einstellungen (auch ungespeichert), misst VRAM und RAM und das Tempo " +
                     $"bei {ModelTest.PromptTarget / 1024}k Prompt + {ModelTest.GenTokens} Token Antwort. Vorher werden alle Modelle entladen.");
        alias = MakeButton("Alias anlegen …");
        Tip(alias, "Kopie dieses Modells mit eigenem Namen, eigener ID und eigenen Einstellungen (z. B. andere Temperatur) – erscheint im Chat und in VS Code als eigenes Modell");
        tune = MakeButton("Optimieren …");
        Tip(tune, "Strata sucht die schnellsten Einstellungen für diesen PC (strata tune auto) und speichert sie beim Preset");
        tune.IsVisible = false;
        remove = MakeButton("Entfernen …", K.Red);
        Tip(save, "Speichern (Strg+S) – llama-swap startet danach neu");
        Tip(discard, "Änderungen verwerfen und den gespeicherten Stand anzeigen");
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
        Caption(f, "Läuft auf", 14, 23, "Wo das Modell läuft – unter jedem Feld steht, ob es mit diesem Kontext und KV-Cache dafür geeignet ist.");
        placement = At(f, new PlacementSwitch(), GField, 14, GInner - GField + 14, 50);
        Tip(placement, "Nur VRAM = alles auf der Grafikkarte (am schnellsten). RAM + VRAM = ein Teil im Arbeitsspeicher (bei MoE die Experten). " +
                       "Nur CPU = ganz auf dem Prozessor. Ein Klick stellt die ideale Aufteilung ein; feinjustieren mit den Feldern darunter.");
        int y1 = 78;

        // Zeile 1: GPU-Schichten | MoE im RAM
        const string layersTip = "Wie viele Schichten des Modells auf der Grafikkarte liegen (-ngl). Der Rest rechnet der Prozessor – langsamer. Einstellbar bei „RAM + VRAM“.";
        const string moeTip = "MoE-Modelle: Experten-Gewichte der ersten N Schichten bleiben im Arbeitsspeicher (--n-cpu-moe) – spart viel VRAM, kostet etwas Tempo.";
        Caption(f, "GPU-Schichten", 14, y1, layersTip);
        layers = At(f, Number(0, 999), GField, y1, 64, 32);
        Tip(layers, layersTip);
        layersHint = Hint(f, "", GField, y1, GCol2Label - GField - 8);
        moeLabel = Caption(f, "MoE im RAM", GCol2Label, y1, moeTip);
        cpuMoe = At(f, Number(0, 999), GCol2Field, y1, 64, 32);
        Tip(cpuMoe, moeTip);
        moeHint = Hint(f, "Schichten", GCol2Field, y1, GInner + 14 - GCol2Field);

        // Zeile 2: Kontext | KV-Cache
        int y2 = y1 + GRowH;
        const string ctxTip = "Wie viel Text das Modell auf einmal sieht (Eingabe + Antwort), in Token. Mehr Kontext braucht mehr Speicher. Eigene Werte: z. B. 40k oder 40960.";
        const string cacheTip = "Speicherformat des Kontexts (KV-Cache): f16 = genau, groß · q8_0 = halb so groß, kaum Unterschied (empfohlen) · q4_0 = klein, etwas ungenauer.";
        Caption(f, "Kontext", 14, y2, ctxTip);
        context = At(f, EditableDropdown(84), GField, y2);
        Tip(context, ctxTip);
        contextHint = Hint(f, "", GField + 90, y2, GCol2Label - GField - 98);
        Caption(f, "KV-Cache", GCol2Label, y2, cacheTip);
        cacheType = At(f, Dropdown(0, "f16", "q8_0", "q4_0"), GCol2Field, y2);
        FitWidth(cacheType, 130);
        Tip(cacheType, cacheTip);

        // Zeile 3: Flash Attention | CPU-Threads
        int y3 = y2 + GRowH;
        const string flashTip = "Flash Attention: schnellere, sparsamere Berechnung des Kontexts. an = immer, aus = nie, auto = llama.cpp entscheidet. Für q8_0/q4_0-Cache nötig.";
        const string threadsTip = "Prozessor-Threads für die Berechnung auf der CPU (-t). 0 = llama.cpp wählt selbst (meist am besten).";
        Caption(f, "Flash Attention", 14, y3, flashTip);
        flash = At(f, Dropdown(0, "an", "aus", "auto"), GField, y3);
        FitWidth(flash, 100);
        Tip(flash, flashTip);
        Caption(f, "CPU-Threads", GCol2Label, y3, threadsTip);
        threads = At(f, Number(0, 256), GCol2Field, y3, 64, 32);
        Tip(threads, threadsTip);
        Hint(f, "0 = auto", GCol2Field + 72, y3, GInner + 14 - GCol2Field - 72);

        // Zeile 4: Bildverständnis
        int y4 = y3 + GRowH;
        const string mmTip = "mmproj-Datei (Bild-Encoder) – ohne sie versteht llama.cpp keine Bilder. Sie muss zum Modell passen.";
        Caption(f, "Bildverständnis", 14, y4, mmTip);
        mmproj = At(f, Dropdown(260), GField, y4);
        Tip(mmproj, mmTip);
        mmprojLoad = At(f, MakeButton("von HF laden"), GField + 268, y4, 0, 32);
        mmprojLoad.IsVisible = false;
        Tip(mmprojLoad, "Die passende mmproj-Datei aus dem Hugging-Face-Repo des Modells laden");

        // Zeile 5: Entladen nach
        int y5 = y4 + GRowH;
        const string ttlTip = "Nach so vielen Minuten ohne Anfrage entlädt llama-swap das Modell und gibt den Speicher frei. 0 = nie entladen.";
        Caption(f, "Entladen nach", 14, y5, ttlTip);
        ttl = At(f, Number(0, 10000), GField, y5, 64, 32);
        Tip(ttl, ttlTip);
        Hint(f, "Min. ohne Anfrage (0 = nie)", GField + 72, y5, 220);

        // Zeile 6: Startparameter (mehrzeilig, bricht um) + „+“
        int y6 = y5 + GRowH;
        const string moreTip = "Weitere Startparameter für llama-server, durch Leerzeichen getrennt. „+“ zeigt die 20 gängigsten mit Erklärung; " +
                               "alle Optionen: Tools/llama.cpp/llama-server --help";
        Caption(f, "Startparameter", 14, y6, moreTip);
        additional = At(f, Input("leer = Standard"), GField, y6, GInner + 14 - GField - 40, 64);
        additional.AcceptsReturn = false;
        additional.TextWrapping = TextWrapping.Wrap;
        additional.VerticalContentAlignment = VerticalAlignment.Top;
        Tip(additional, moreTip);
        var startPlus = At(f, MakeButton("+"), GInner + 14 - 32, y6, 32, 32);
        startPlus.Padding = new Thickness(0);
        Tip(startPlus, "Gängige Startoptionen an- und abwählen (mit Erklärung beim Darüberfahren)");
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
