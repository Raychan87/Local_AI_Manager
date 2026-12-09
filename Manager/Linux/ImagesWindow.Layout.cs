using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// Fenster „ComfyUI“, Teil 2: festes Raster wie im Fenster „Modelle“. Das Fenster hat eine feste Größe; Kopf, Karten, Statuszeile
/// und Knöpfe haben ihren festen Platz. Beim Wechsel des Eintrags oder Reiters ändern sich nur Inhalte und Sichtbarkeit – nichts
/// verschiebt sich. Wie ImagesWindow.Layout.cs unter Windows.
/// </summary>
internal sealed partial class ImagesWindow
{
    // ---------------- Raster (Pixel, relativ zur Detailfläche 968 × 820)
    private const int GW = 968;                    // Breite der Detailfläche
    private const int GLW = 580;                   // linke Kartenspalte
    private const int GRX = 596, GRW = 372;        // rechte Kartenspalte
    private const int GPageY = 138;                // Seiten (Karten, Status, Knöpfe) beginnen unter dem Kopf
    private const int GCardH = 602;                // Kartenhöhe bis zur Statuszeile (Seitenkoordinaten)
    private const int GStatusY = 614, GButtonsY = 644;
    private const int GInner = 552;                // Innenbreite der linken Karte (580 − 2 × 14)
    private const int GField = 134;                // Feldspalte in den Formular-Karten
    private const int GRInner = 344;               // Innenbreite der rechten Karte (372 − 2 × 14)

    // ---------------- Kopf (für alle Seiten gleich)
    private TextBlock title = null!, subtitle = null!, usage = null!, warning = null!, status = null!;
    private StackPanel chips = null!;
    private double chipsUsed;

    // ---------------- Rezept
    private Canvas recipePage = null!;
    private readonly Button[] rTabs = new Button[3];
    private Canvas rTabFiles = null!, rTabSettings = null!, rTabHint = null!;
    private int recipeTab;
    private TextBlock rFilesInfo = null!, rHintInfo = null!;
    private TextBox rHint = null!;
    private ListBox rFiles = null!;
    private Button rLoadMissing = null!, rSave = null!, rDiscard = null!, rFolder = null!, rRecipeValues = null!, rCopy = null!, rRemove = null!, rAddStyle = null!, rHintReset = null!;
    private WrapPanel rStyles = null!;
    private ComboBox rNewStyle = null!, rDefaultStyle = null!;
    private TextBlock rStyleHint = null!, rRecipeStyles = null!, rDefaultStyleCaption = null!;
    private CheckBox rOn = null!, rDefault = null!;
    private Grid rSampler = null!;
    private RecipeMemoryView rMemory = null!;

    // ---------------- Datei
    private Canvas filePage = null!;
    private TextBlock dSource = null!;
    private ListBox dUsers = null!;
    private HyperlinkButton dPage = null!;
    private Button dLoad = null!, dVerify = null!, dExplorer = null!, dDelete = null!;

    // ---------------- Figur
    private Canvas characterPage = null!;
    private TextBox fLabel = null!, fAliases = null!, fDescription = null!, fOutfits = null!;
    private CheckBox fAdult = null!;
    private ComboBox fGender = null!;
    private Canvas fLoras = null!;
    private Image fImage = null!;
    private Border fImageBack = null!;
    private TextBlock fNoImage = null!;
    private Button fSave = null!, fDiscard = null!, fFolder = null!, fRemove = null!;

    // ---------------- Extra
    private Canvas extraPage = null!;
    private TextBox xLabel = null!, xDescription = null!, xTags = null!;
    private ComboBox xKind = null!;
    private Canvas xLoras = null!;
    private TextBlock xChat = null!;
    private Button xSave = null!, xDiscard = null!, xFolder = null!, xRemove = null!;

    // ================================================================== Helfer

    /// <summary>Einzeilige Anzeige mit fester Breite; zu lange Texte enden mit „…“ (voller Text als Tooltip).</summary>
    private static TextBlock Line(Panel parent, double x, double y, double w, string color = K.Dimmed)
    {
        TextBlock l = Label("", color, trim: true);
        l.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Tip(l, l.Text); };
        return At(parent, l, x, y, w, 20);
    }

    /// <summary>Mehrzeiliger Text mit fester Fläche (bricht um, schneidet unten ab).</summary>
    private static TextBlock Block(Panel parent, double x, double y, double w, double h)
    {
        TextBlock l = Label("", K.Dimmed);
        l.ClipToBounds = true;
        return At(parent, l, x, y, w, h);
    }

    private static Card NewCard(Panel parent, string heading, double x, double y, double w, double h)
    {
        Card c = At(parent, new Card(), x, y, w, h);
        CardTitle(c, heading);
        return c;
    }

    /// <summary>Seite unter dem Kopf: Karten, Statuszeile (gemeinsam) und eigene Knopfleiste.</summary>
    private static Canvas NewPage(Canvas detail, params Button[] buttons)
    {
        Canvas p = At(detail, new Canvas { IsVisible = false }, 0, GPageY, GW, 820 - GPageY);
        var bar = At(p, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }, 0, GButtonsY, GW, 38);
        foreach (Button b in buttons)
        {
            b.MinWidth = 96;
            b.Height = 38;
            b.Padding = new Thickness(16, 0);
            bar.Children.Add(b);
        }
        return p;
    }

    /// <summary>Mehrzeiliges Eingabefeld (bricht um, Bildlaufleiste nur bei Bedarf).</summary>
    private static TextBox Multiline(string hint, int lines)
    {
        TextBox t = Input(hint);
        t.AcceptsReturn = true;
        t.TextWrapping = TextWrapping.Wrap;
        t.VerticalContentAlignment = VerticalAlignment.Top;
        t.Height = 19 * lines + 12;
        return t;
    }

    private static CheckBox MakeCheckBox(string text) => new() { Content = text };

    /// <summary>Zahlenfeld mit Nachkommastellen (ohne Pfeilknöpfe: Pfeiltasten und Mausrad).</summary>
    private static NumericUpDown Decimal(double min, double max, decimal increment) => new()
    {
        Minimum = (decimal)min, Maximum = (decimal)max, Increment = increment, Value = (decimal)min, FormatString = "0.00", ShowButtonSpinner = false,
        ParsingNumberStyle = NumberStyles.Float, MinHeight = 32, Height = 32,
        VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Right,
    };

    private static HyperlinkButton Link(string text = "") => new() { Content = text, Padding = new Thickness(0) };

    /// <summary>Chips in der festen Kopfzeile: neu beginnen.</summary>
    private void ClearChips()
    {
        chips.Children.Clear();
        chipsUsed = 0;
    }

    /// <summary>Chip anhängen; passt er nicht mehr in die feste Zeile, bleibt er ausgeblendet.</summary>
    private void AddChip(Control chip)
    {
        chips.Children.Add(chip);
        chip.Measure(Size.Infinity);
        double w = chip.DesiredSize.Width;
        if (chipsUsed + w > GW) chip.IsVisible = false;
        else chipsUsed += w;
    }

    // ================================================================== Aufbau

    private Canvas BuildDetail()
    {
        var d = new Canvas { Width = GW, Height = 820, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };

        // ---------------- Kopf: Titel, Unterzeile, Chips, Zweck, Warnung – je eine feste Zeile
        title = At(d, Label("", K.Text, 20, bold: true, trim: true), 0, 0, GW, 30);
        subtitle = Line(d, 0, 33, GW);
        chips = At(d, new StackPanel { Orientation = Orientation.Horizontal, ClipToBounds = true }, 0, 57, GW, 30);
        usage = Line(d, 0, 91, GW, K.Text);
        warning = Line(d, 0, 113, GW, K.Red);

        BuildRecipePage(d);
        BuildFilePage(d);
        BuildCharacterPage(d);
        BuildExtraPage(d);
        // Statuszeile über allen Seiten an derselben Stelle (zuletzt hinzugefügt = liegt oben)
        status = Line(d, 0, GPageY + GStatusY, GW);
        return d;
    }

    private void BuildRecipePage(Canvas d)
    {
        rSave = MakeButton("Speichern", K.AccentDark);
        Tip(rSave, "Speichern (Strg+S) – der Bild-MCP startet danach neu");
        rDiscard = MakeButton("Verwerfen");
        rCopy = MakeButton("Kopieren …");
        Tip(rCopy, "Eigenes Rezept auf Basis von diesem anlegen (z. B. mit festem Stil, anderen Sampler-Werten oder eigenem Prompt-Hinweis)");
        rFolder = MakeButton("Rezept-Ordner öffnen");
        rRemove = MakeButton("Entfernen …", K.Red);
        recipePage = NewPage(d, rSave, rDiscard, rCopy, rFolder, rRemove);

        // ---------------- Karte „Rezept“ mit drei Reitern
        Card card = At(recipePage, new Card(), 0, 0, GLW, GCardH);
        string[] names = { "Modelldateien", "Einstellungen", "Prompt-Hinweis" };
        int[] widths = { 140, 130, 150 };
        for (int i = 0, x = 14; i < 3; x += widths[i] + 8, i++)
        {
            Button b = At(card, MakeButton(names[i]), x, 12, widths[i], 34);
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            int nr = i;
            b.Click += (_, _) => ShowRecipeTab(nr);
            rTabs[i] = b;
        }
        Canvas Tab() => At(card, new Canvas { IsVisible = false, ClipToBounds = true }, 14, 56, GInner, GCardH - 56 - 14);
        rTabFiles = Tab();
        rTabSettings = Tab();
        rTabHint = Tab();

        // Reiter „Modelldateien“
        rFiles = At(rTabFiles, List(), 0, 0, GInner, 460);
        Tip(rFiles, "Doppelklick: Datei im Reiter „Modelle“ zeigen");
        rFilesInfo = Line(rTabFiles, 0, 478, 380);
        rLoadMissing = At(rTabFiles, MakeButton("Fehlende laden", K.AccentDark), GInner - 160, 470, 160, 34);
        rLoadMissing.HorizontalContentAlignment = HorizontalAlignment.Center;

        // Reiter „Einstellungen“
        rOn = At(rTabSettings, MakeCheckBox("Eingeschaltet – der Bild-MCP bietet das Rezept an"), 0, 0);
        rDefault = At(rTabSettings, MakeCheckBox("Standard im Bereich"), 0, 32);
        Tip(rDefault, "Wird genommen, wenn im Chat kein Rezept genannt ist. Die anderen Rezepte des Bereichs verlieren dann den Standard.");
        At(rTabSettings, Label("Sampler", K.Accent, 14, bold: true), 0, 76);
        Line(rTabSettings, 0, 100, GInner).Text = "Gelb = eigener Wert statt Rezeptwert. Mehr Schritte = genauer, aber langsamer.";
        rSampler = At(rTabSettings, new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,Auto,Auto") }, 0, 128);
        rRecipeValues = At(rTabSettings, MakeButton("Werte aus dem Rezept"), 0, 492, 200, 34);
        rRecipeValues.HorizontalContentAlignment = HorizontalAlignment.Center;
        Tip(rRecipeValues, "Eigene Sampler-Werte verwerfen (gilt nach dem Speichern)");

        // Reiter „Prompt-Hinweis“
        rHint = At(rTabHint, Multiline("", 1), 0, 0, GInner, 470);
        Tip(rHint, "So schreibt die KI im Chat den Prompt für dieses Rezept. Der Bild-MCP setzt den Text in die Werkzeugbeschreibung.");
        rHintInfo = Line(rTabHint, 0, 500, GInner - 190);
        rHintReset = At(rTabHint, MakeButton("Text aus dem Rezept"), GInner - 180, 492, 180, 34);
        rHintReset.HorizontalContentAlignment = HorizontalAlignment.Center;
        Tip(rHintReset, "Eigene Fassung verwerfen und den Hinweis aus recipe.json nehmen (gilt nach dem Speichern)");

        // ---------------- Karte „Grafikspeicher“
        Card mem = NewCard(recipePage, "Grafikspeicher", GRX, 0, GRW, 330);
        rMemory = At(mem, new RecipeMemoryView(), 14, 40, GRInner, 280);

        // ---------------- Karte „Stile“
        Card st = NewCard(recipePage, "Stile", GRX, 346, GRW, GCardH - 346);
        rRecipeStyles = Block(st.Inner, 14, 40, GRInner, 38);
        rStyles = At(st, new WrapPanel { ClipToBounds = true }, 14, 80, GRInner, 60);
        rNewStyle = At(st, Dropdown(236), 14, 146);
        rAddStyle = At(st, MakeButton("+ Stil"), 258, 146, 100, 32);
        rAddStyle.HorizontalContentAlignment = HorizontalAlignment.Center;
        Tip(rAddStyle, "Stil-Extra (LoRA) diesem Rezept hinzufügen – die KI kann ihn dann mit dem Parameter style wählen");
        rDefaultStyleCaption = Caption(st.Inner, "Standard-Stil", 14, 190);
        rDefaultStyle = At(st, Dropdown(236), 122, 190);
        Tip(rDefaultStyle, "Dieser Stil wird immer genommen, wenn im Chat kein anderer genannt wird");
        rStyleHint = Block(st.Inner, 14, 152, GRInner, 36);
    }

    private void BuildFilePage(Canvas d)
    {
        dLoad = MakeButton("Herunterladen", K.AccentDark);
        dVerify = MakeButton("Prüfsumme prüfen");
        Tip(dVerify, "SHA256 der Datei mit der bekannten Prüfsumme vergleichen (findet beschädigte Downloads)");
        dExplorer = MakeButton("Im Dateimanager zeigen");
        dDelete = MakeButton("In den Papierkorb …", K.Red);
        filePage = NewPage(d, dLoad, dVerify, dExplorer, dDelete);

        Card users = NewCard(filePage, "Genutzt von", 0, 0, GLW, GCardH);
        dUsers = At(users, List(), 14, 44, GInner, GCardH - 58);
        Tip(dUsers, "Doppelklick: Rezept, Figur bzw. Extra zeigen");

        Card source = NewCard(filePage, "Quelle", GRX, 0, GRW, GCardH);
        dSource = Block(source.Inner, 14, 44, GRInner, 480);
        dSource.Fg(K.Text);
        dPage = At(source, Link(), 14, 540, GRInner, 40);
        dPage.VerticalAlignment = VerticalAlignment.Top;
    }

    private void BuildCharacterPage(Canvas d)
    {
        fSave = MakeButton("Speichern", K.AccentDark);
        Tip(fSave, "Speichern (Strg+S) – der Bild-MCP startet danach neu");
        fDiscard = MakeButton("Verwerfen");
        fFolder = MakeButton("Figur-Ordner öffnen");
        fRemove = MakeButton("Entfernen …", K.Red);
        characterPage = NewPage(d, fSave, fDiscard, fFolder, fRemove);

        Card c = NewCard(characterPage, "Figur", 0, 0, GLW, 320);
        int fw = GLW - GField - 14;
        Caption(c.Inner, "Anzeigename", 14, 44);
        fLabel = At(c, Input("Anzeigename"), GField, 44, fw, 32);
        Caption(c.Inner, "Aliase", 14, 84);
        fAliases = At(c, Input("weitere Namen, mit Komma getrennt"), GField, 84, fw, 32);
        Caption(c.Inner, "Alter", 14, 120);
        fAdult = At(c, MakeCheckBox("eindeutig erwachsen"), GField, 120);
        Tip(fAdult, "Nur dann darf die Figur in NSFW-Rezepten vorkommen.");
        Caption(c.Inner, "Geschlecht", GField + fw - 140 - 100, 120);
        fGender = At(c, Dropdown(140, ImageCatalog.Genders.Select(g => g.Label).ToArray()), GField + fw - 140, 116);
        Tip(fGender, "Daraus setzt der Bild-MCP die Personenzahl (1girl, 1boy, 2girls …).");
        Caption(c.Inner, "Beschreibung", 14, 156);
        fDescription = At(c, Multiline("Tags für Rezepte ohne passende LoRA, z. B. 1girl, short silver hair, green eyes", 2), GField, 160, fw);
        Caption(c.Inner, "Outfits", 14, 214);
        fOutfits = At(c, Multiline("je Zeile:  name: tags   (standard: … wird automatisch gesetzt)", 4), GField, 218, fw);

        Card img = NewCard(characterPage, "Referenzbild", GRX, 0, GRW, 320);
        fImage = new Image { Stretch = Stretch.Uniform };
        fImageBack = At(img, new Border { Child = fImage, CornerRadius = new CornerRadius(4), ClipToBounds = true }.Bg(K.Surface), 14, 44, GRInner, 262);
        fNoImage = Block(img.Inner, 14, 44, GRInner, 60);
        fImageBack.PointerPressed += (_, _) => RevealCharacterImage();
        fNoImage.PointerPressed += (_, _) => RevealCharacterImage();

        Card l = NewCard(characterPage, "LoRAs je Modell-Familie", 0, 336, GW, GCardH - 336);
        fLoras = new Canvas { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
        At(l, new ScrollViewer { Content = fLoras, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled },
           14, 40, GW - 28, GCardH - 336 - 52);
    }

    private void BuildExtraPage(Canvas d)
    {
        xSave = MakeButton("Speichern", K.AccentDark);
        Tip(xSave, "Speichern (Strg+S) – der Bild-MCP startet danach neu");
        xDiscard = MakeButton("Verwerfen");
        xFolder = MakeButton("Extra-Ordner öffnen");
        xRemove = MakeButton("Entfernen …", K.Red);
        extraPage = NewPage(d, xSave, xDiscard, xFolder, xRemove);

        Card c = NewCard(extraPage, "Extra", 0, 0, GLW, 320);
        int fw = GLW - GField - 14;
        Caption(c.Inner, "Anzeigename", 14, 44);
        xLabel = At(c, Input("Anzeigename"), GField, 44, fw, 32);
        Caption(c.Inner, "Art", 14, 84);
        xKind = At(c, Dropdown(220), GField, 84);
        Caption(c.Inner, "Beschreibung", 14, 124);
        xDescription = At(c, Multiline("Wofür? Hilft der KI beim Auswählen, z. B. „französisches Dienstmädchenkleid mit Rüschen“", 3), GField, 128, fw);
        Caption(c.Inner, "Ersatz-Tags", 14, 204);
        xTags = At(c, Input("Tags für Familien ohne passende LoRA (leer = dann Fehlermeldung an die KI)"), GField, 204, fw, 32);

        Card chat = NewCard(extraPage, "Im Chat", GRX, 0, GRW, 320);
        xChat = Block(chat.Inner, 14, 44, GRInner, 262);

        Card l = NewCard(extraPage, "LoRAs je Modell-Familie", 0, 336, GW, GCardH - 336);
        xLoras = new Canvas { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
        At(l, new ScrollViewer { Content = xLoras, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled },
           14, 40, GW - 28, GCardH - 336 - 52);
    }

    /// <summary>Reiter der Rezept-Karte umschalten (Inhalte liegen übereinander, nur die Sichtbarkeit wechselt).</summary>
    private void ShowRecipeTab(int nr)
    {
        recipeTab = nr;
        rTabFiles.IsVisible = nr == 0;
        rTabSettings.IsVisible = nr == 1;
        rTabHint.IsVisible = nr == 2;
        for (int i = 0; i < 3; i++) rTabs[i].Classes.Set("accent", i == nr);
    }

    // ================================================================== Grafikspeicher eines Rezepts

    /// <summary>
    /// Karte „Grafikspeicher“: Grafikkarte und Urteil, ein Balken für den größten Schritt (Modell, VAE, Rechnen gegen den VRAM der
    /// Karte), darunter alle Schritte, die ComfyUI nacheinander lädt.
    /// </summary>
    private sealed class RecipeMemoryView : Control
    {
        private RecipeEstimate? e;
        private string gpuName = "";
        private static readonly IBrush VaeColor = new SolidColorBrush(Color.FromRgb(0x8A, 0x84, 0x99));
        private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

        public RecipeMemoryView() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

        public void Set(RecipeEstimate? estimate, string gpu)
        {
            e = estimate;
            gpuName = gpu;
            InvalidateVisual();
        }

        private static string G(long b) => (b / 1073741824.0).ToString("0.0", De);

        public static string FitColor(RecipeFit f) => f switch
        {
            RecipeFit.Fits => K.Green, RecipeFit.Tight => K.Yellow, RecipeFit.Offload => K.Red, _ => K.Dimmed,
        };

        public override void Render(DrawingContext g)
        {
            if (e == null) return;
            double width = Bounds.Width, height = Bounds.Height;
            const double small = Draw.FontSize * 0.85;

            // Grafikkarte links, Urteil rechts
            string verdict = (e.Fit == RecipeFit.Fits ? "✓ " : e.Fit == RecipeFit.Unknown ? "" : "⚠ ") + e.Verdict;
            double vw = Draw.Width(verdict, small) + 2;
            Draw.Text(g, gpuName, new Rect(0, 0, width - vw - 8, 18), K.Dimmed, small);
            Draw.Text(g, verdict, new Rect(width - vw, 0, vw, 18), FitColor(e.Fit), small, right: true);

            // Balken: größter Schritt gegen den VRAM der Karte
            const double labelW = 52, sumW = 92, h = 14, y = 30;
            var track = new Rect(labelW, y, width - labelW - sumW, h);
            Draw.Text(g, "VRAM", new Rect(0, y - 2, labelW, h + 4), K.Text, Draw.FontSize, bold: true, vcenter: true);
            var rounded = new RoundedRect(track, h / 2);
            g.DrawRectangle(Ui.Brush(Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light ? K.Border : K.Surface), null, rounded);
            RecipeStage p = e.Peak;
            double scale = Math.Max(e.Total, p.Total) * 1.02;
            if (scale > 0)
            {
                double x = track.X;
                using (g.PushClip(rounded))
                {
                    foreach (var (bytes, color) in new[] { (p.Weights, Ui.Brush(K.Accent)), (p.Vae, VaeColor), (p.Work, Ui.Brush(K.Blue)) })
                    {
                        double w = bytes / scale * track.Width;
                        if (w <= 0) continue;
                        g.DrawRectangle(color, null, new Rect(x, track.Y, w, h));
                        x += w;
                    }
                    if (e.Total > 0 && p.Total > e.Total)
                    {
                        double gx0 = track.X + e.Total / scale * track.Width;
                        g.DrawRectangle(Draw.WithAlpha(K.Red, 0.47), null, new Rect(gx0, track.Y, Math.Max(0, x - gx0), h));
                    }
                }
                if (e.Total > 0)
                {
                    double gx = track.X + e.Total / scale * track.Width;
                    g.DrawLine(new Pen(Ui.Brush(K.Text), 2), new Point(gx, track.Y - 2), new Point(gx, track.Bottom + 2));
                }
            }
            string sum = e.Total > 0 ? $"{G(p.Total)} / {G(e.Total)} GB" : $"{G(p.Total)} GB";
            Draw.Text(g, sum, new Rect(track.Right + 6, y - 2, sumW - 6, h + 4), e.Total > 0 && p.Total > e.Total ? K.Red : K.Text, small, right: true, vcenter: true);

            // Legende
            double lx = labelW, ly = 52;
            foreach (var (name, bytes, color) in new[] { ("Modell", p.Weights, Ui.Brush(K.Accent)), ("VAE", p.Vae, VaeColor), ("Rechnen", p.Work, Ui.Brush(K.Blue)) })
            {
                g.DrawRectangle(color, null, new Rect(lx, ly + 4, 10, 10), 3, 3);
                string t = $"{name} {G(bytes)}";
                g.DrawText(Draw.Format(t, small, Ui.Brush(K.Dimmed)), new Point(lx + 14, ly + 1));
                lx += 22 + Draw.Width(t, small);
            }

            // Schritte: der größte zählt
            double sy = 82;
            Draw.Text(g, "Größter Schritt zählt – ComfyUI lädt nacheinander:", new Rect(0, sy, width, 18), K.Dimmed, small);
            sy += 22;
            const int maxRows = 6;
            var rows = e.Stages.Count <= maxRows ? e.Stages : e.Stages.Take(maxRows - 1).ToList();
            int nr = 1;
            foreach (RecipeStage s in rows)
            {
                bool peak = ReferenceEquals(s, p);
                string c = peak ? K.Text : K.Dimmed;
                string val = G(s.Total) + " GB";
                double w = Draw.Width(val, small, peak) + 2;
                Draw.Text(g, $"{nr++}. {s.Title}", new Rect(0, sy, width - w - 8, 18), c, small, peak);
                Draw.Text(g, val, new Rect(width - w, sy, w, 18), c, small, peak, right: true);
                sy += 21;
            }
            if (rows.Count < e.Stages.Count)
            {
                Draw.Text(g, $"… und {e.Stages.Count - rows.Count} weitere", new Rect(0, sy, width, 18), K.Dimmed, small);
                sy += 21;
            }
            var note = new FormattedText("Schätzung aus den Dateigrößen (ca. 1 Megapixel bzw. Kachel). Ein Sprachmodell wird vorher entladen.",
                                         CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default), small, Ui.Brush(K.Dimmed))
            { MaxTextWidth = width };
            g.DrawText(note, new Point(0, Math.Max(sy + 4, height - 36)));
        }
    }
}
