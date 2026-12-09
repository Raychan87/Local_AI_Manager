using System.Drawing.Drawing2D;

namespace Local_AI_Manager;

/// <summary>
/// Fenster „ComfyUI“, Teil 2: festes Raster wie im Fenster „Modelle“. Das Fenster hat eine feste Größe; Kopf, Karten, Statuszeile
/// und Knöpfe haben ihren festen Platz. Beim Wechsel des Eintrags oder Reiters ändern sich nur Inhalte und Sichtbarkeit – nichts
/// verschiebt sich. Während des Umbaus wird nicht gezeichnet (kein Flackern).
/// </summary>
internal sealed partial class ImagesWindow
{
    // ---------------- Raster (Pixel bei 96 dpi, relativ zur Detailfläche 968 × 820)
    private const int GW = 968;                    // Breite der Detailfläche
    private const int GLW = 580;                   // linke Kartenspalte
    private const int GRX = 596, GRW = 372;        // rechte Kartenspalte
    private const int GPageY = 138;                // Seiten (Karten, Status, Knöpfe) beginnen unter dem Kopf
    private const int GCardH = 602;                // Kartenhöhe bis zur Statuszeile (Seitenkoordinaten)
    private const int GStatusY = 614, GButtonsY = 644;
    private const int GInner = 552;                // Innenbreite der linken Karte (580 − 2 × 14)
    private const int GField = 134;                // Feldspalte in den Formular-Karten
    private const int GRInner = 344;               // Innenbreite der rechten Karte (372 − 2 × 14)

    private ToolTip tips = null!;

    // ---------------- Kopf (für alle Seiten gleich)
    private Label title = null!, subtitle = null!, usage = null!, warning = null!, status = null!;
    private FlowLayoutPanel chips = null!;

    // ---------------- Rezept
    private Panel recipePage = null!;
    private readonly Button[] rTabs = new Button[3];
    private Panel rTabFiles = null!, rTabSettings = null!, rTabHint = null!;
    private int recipeTab;
    private Label rFilesInfo = null!, rHintInfo = null!;
    private TextBox rHint = null!;
    private ListBox rFiles = null!;
    private Button rLoadMissing = null!, rSave = null!, rDiscard = null!, rFolder = null!, rRecipeValues = null!, rCopy = null!, rRemove = null!, rAddStyle = null!, rHintReset = null!;
    private FlowLayoutPanel rStyles = null!;
    private ComboBox rNewStyle = null!, rDefaultStyle = null!;
    private Label rStyleHint = null!, rRecipeStyles = null!, rDefaultStyleCaption = null!;
    private CheckBox rOn = null!, rDefault = null!;
    private TableLayoutPanel rSampler = null!;
    private RecipeMemoryView rMemory = null!;

    // ---------------- Datei
    private Panel filePage = null!;
    private Label dSource = null!;
    private ListBox dUsers = null!;
    private LinkLabel dPage = null!;
    private Button dLoad = null!, dVerify = null!, dExplorer = null!, dDelete = null!;

    // ---------------- Figur
    private Panel characterPage = null!;
    private TextBox fLabel = null!, fAliases = null!, fDescription = null!, fOutfits = null!;
    private CheckBox fAdult = null!;
    private ComboBox fGender = null!;
    private Panel fLoras = null!;
    private PictureBox fImage = null!;
    private Label fNoImage = null!;
    private Button fSave = null!, fDiscard = null!, fFolder = null!, fRemove = null!;

    // ---------------- Extra
    private Panel extraPage = null!;
    private TextBox xLabel = null!, xDescription = null!, xTags = null!;
    private ComboBox xKind = null!;
    private Panel xLoras = null!;
    private Label xChat = null!;
    private Button xSave = null!, xDiscard = null!, xFolder = null!, xRemove = null!;

    // ================================================================== Helfer

    private Label CardTitle(Control parent, string text) =>
        At(parent, new Label { Text = text, AutoSize = true, Font = new Font("Segoe UI Semibold", 11.5f), ForeColor = ThemeColors.Accent, UseMnemonic = false }, 14, 10);

    /// <summary>Beschriftung links vom Feld (senkrecht mittig zu einem 32 px hohen Feld in Zeile y).</summary>
    private Label Caption(Control parent, string text, int x, int y) =>
        At(parent, new Label { Text = text, AutoSize = true, ForeColor = ThemeColors.Dimmed, UseMnemonic = false }, x, y + 7);

    /// <summary>Einzeilige Anzeige mit fester Breite; zu lange Texte enden mit „…“ (voller Text als Tooltip).</summary>
    private Label Line(Control parent, int x, int y, int w, Color? color = null)
    {
        var l = new Label { AutoSize = false, AutoEllipsis = true, ForeColor = color ?? ThemeColors.Dimmed, UseMnemonic = false };
        l.TextChanged += (_, _) => tips.SetToolTip(l, l.Text);
        return At(parent, l, x, y, w, 20);
    }

    /// <summary>Mehrzeiliger Text mit fester Fläche (bricht um, schneidet unten ab).</summary>
    private Label Block(Control parent, int x, int y, int w, int h) =>
        At(parent, new Label { AutoSize = false, ForeColor = ThemeColors.Dimmed, UseMnemonic = false }, x, y, w, h);

    private Card NewCard(Control parent, string heading, int x, int y, int w, int h)
    {
        Card c = At(parent, new Card(), x, y, w, h);
        CardTitle(c, heading);
        return c;
    }

    /// <summary>Seite unter dem Kopf: Karten, Statuszeile (gemeinsam) und eigene Knopfleiste.</summary>
    private Panel NewPage(Control detail, params Button[] buttons)
    {
        Panel p = At(detail, new Panel { Visible = false }, 0, GPageY, GW, 820 - GPageY);
        var bar = At(p, new FlowLayoutPanel { WrapContents = false, AutoSize = false }, 0, GButtonsY, GW, 40);
        foreach (Button b in buttons)
        {
            b.MinimumSize = new Size(0, S(38));
            b.Margin = new Padding(0, 0, S(8), 0);
            bar.Controls.Add(b);
        }
        return p;
    }

    private TextBox Multiline(string hint, int lines)
    {
        var t = Input(hint, S(420));
        t.Multiline = true;
        t.ScrollBars = ScrollBars.None;
        t.Height = t.Font.Height * lines + S(10);
        return t;
    }

    /// <summary>Bildlaufleiste nur, wenn der Text nicht in das Feld passt (sonst stört sie nur).</summary>
    private static void ScrollWhenNeeded(TextBox t)
    {
        int lines = t.GetLineFromCharIndex(Math.Max(0, t.TextLength)) + 1;
        ScrollBars wanted = lines * t.Font.Height > t.ClientSize.Height - 4 ? ScrollBars.Vertical : ScrollBars.None;
        if (t.ScrollBars != wanted) t.ScrollBars = wanted;
    }

    // ================================================================== Aufbau

    private Panel BuildDetail()
    {
        var d = new Panel { Dock = DockStyle.Fill };

        // ---------------- Kopf: Titel, Unterzeile, Chips, Zweck, Warnung – je eine feste Zeile
        title = At(d, new Label { AutoSize = false, AutoEllipsis = true, Font = new Font("Segoe UI Semibold", 15f), UseMnemonic = false }, 0, 0, GW, 30);
        subtitle = Line(d, 0, 33, GW);
        chips = At(d, new FlowLayoutPanel { WrapContents = false, AutoSize = false }, 0, 57, GW, 30);
        usage = Line(d, 0, 91, GW, ThemeColors.Text);
        warning = Line(d, 0, 113, GW, ThemeColors.Red);

        BuildRecipePage(d);
        BuildFilePage(d);
        BuildCharacterPage(d);
        BuildExtraPage(d);
        // Statuszeile über allen Seiten an derselben Stelle (zuletzt hinzugefügt = liegt oben)
        status = Line(d, 0, GPageY + GStatusY, GW);
        status.BringToFront();
        return d;
    }

    private void BuildRecipePage(Control d)
    {
        rSave = MakeButton("Speichern", ThemeColors.AccentDark);
        rDiscard = MakeButton("Verwerfen", ThemeColors.Surface);
        rCopy = MakeButton("Kopieren …", ThemeColors.Surface);
        tips.SetToolTip(rCopy, "Eigenes Rezept auf Basis von diesem anlegen (z. B. mit festem Stil, anderen Sampler-Werten oder eigenem Prompt-Hinweis)");
        rFolder = MakeButton("Rezept-Ordner öffnen", ThemeColors.Surface);
        rRemove = MakeButton("Entfernen …", ThemeColors.Red);
        recipePage = NewPage(d, rSave, rDiscard, rCopy, rFolder, rRemove);

        // ---------------- Karte „Rezept“ mit drei Reitern
        Card card = At(recipePage, new Card(), 0, 0, GLW, GCardH);
        string[] names = { "Modelldateien", "Einstellungen", "Prompt-Hinweis" };
        int[] widths = { 140, 130, 150 };
        for (int i = 0, x = 14; i < 3; x += widths[i] + 8, i++)
        {
            Button b = At(card, MakeButton(names[i], ThemeColors.Surface), x, 12, widths[i], 34);
            b.AutoSize = false;
            int nr = i;
            b.Click += (_, _) => ShowRecipeTab(nr);
            rTabs[i] = b;
        }
        Panel Tab() => At(card, new Panel { Visible = false }, 14, 56, GInner, GCardH - 56 - 14);
        rTabFiles = Tab();
        rTabSettings = Tab();
        rTabHint = Tab();

        // Reiter „Modelldateien“
        rFiles = At(rTabFiles, new ListBox
        {
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = S(46), BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text,
            BorderStyle = BorderStyle.None, IntegralHeight = false,
        }, 0, 0, GInner, 460);
        tips.SetToolTip(rFiles, "Doppelklick: Datei im Reiter „Modelle“ zeigen");
        rFilesInfo = Line(rTabFiles, 0, 478, 380);
        rLoadMissing = At(rTabFiles, MakeButton("Fehlende laden", ThemeColors.AccentDark), GInner - 160, 470, 160, 34);
        rLoadMissing.AutoSize = false;

        // Reiter „Einstellungen“
        rOn = At(rTabSettings, MakeCheckBox("Eingeschaltet – der Bild-MCP bietet das Rezept an"), 0, 4);
        rDefault = At(rTabSettings, MakeCheckBox("Standard im Bereich"), 0, 34);
        tips.SetToolTip(rDefault, "Wird genommen, wenn im Chat kein Rezept genannt ist. Die anderen Rezepte des Bereichs verlieren dann den Standard.");
        At(rTabSettings, new Label { Text = "Sampler", AutoSize = true, Font = new Font("Segoe UI Semibold", 10.5f), ForeColor = ThemeColors.Accent }, 0, 76);
        Line(rTabSettings, 0, 100, GInner).Text = "Gelb = eigener Wert statt Rezeptwert. Mehr Schritte = genauer, aber langsamer.";
        rSampler = At(rTabSettings, new TableLayoutPanel { AutoSize = true, ColumnCount = 6 }, 0, 128);
        for (int c = 0; c < 6; c++) rSampler.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        rRecipeValues = At(rTabSettings, MakeButton("Werte aus dem Rezept", ThemeColors.Surface), 0, 492, 200, 34);
        rRecipeValues.AutoSize = false;
        tips.SetToolTip(rRecipeValues, "Eigene Sampler-Werte verwerfen (gilt nach dem Speichern)");

        // Reiter „Prompt-Hinweis“
        // Textfeld mit Innenrand: Fläche in Feldfarbe, das Feld selbst ohne Rahmen darin
        Panel hintBack = At(rTabHint, new Panel { BackColor = ThemeColors.Surface }, 0, 0, GInner, 470);
        rHint = At(hintBack, new TextBox
        {
            Multiline = true, ScrollBars = ScrollBars.None, BorderStyle = BorderStyle.None, WordWrap = true, AcceptsReturn = true,
            BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text,
        }, 12, 10, GInner - 18, 450);
        tips.SetToolTip(rHint, "So schreibt die KI im Chat den Prompt für dieses Rezept. Der Bild-MCP setzt den Text in die Werkzeugbeschreibung.");
        rHintInfo = Line(rTabHint, 0, 500, GInner - 190);
        rHintReset = At(rTabHint, MakeButton("Text aus dem Rezept", ThemeColors.Surface), GInner - 180, 492, 180, 34);
        rHintReset.AutoSize = false;
        tips.SetToolTip(rHintReset, "Eigene Fassung verwerfen und den Hinweis aus recipe.json nehmen (gilt nach dem Speichern)");

        // ---------------- Karte „Grafikspeicher“
        Card mem = NewCard(recipePage, "Grafikspeicher", GRX, 0, GRW, 330);
        rMemory = At(mem, new RecipeMemoryView(), 14, 40, GRInner, 280);

        // ---------------- Karte „Stile“
        Card st = NewCard(recipePage, "Stile", GRX, 346, GRW, GCardH - 346);
        rRecipeStyles = Block(st, 14, 40, GRInner, 38);
        rStyles = At(st, new FlowLayoutPanel { WrapContents = true, AutoSize = false }, 14, 80, GRInner, 60);
        rNewStyle = At(st, Dropdown(S(236)), 14, 146);
        rNewStyle.DropDownWidth = S(360);
        rAddStyle = At(st, MakeButton("+ Stil", ThemeColors.Surface), 258, 146, 100, 32);
        rAddStyle.AutoSize = false;
        tips.SetToolTip(rAddStyle, "Stil-Extra (LoRA) diesem Rezept hinzufügen – die KI kann ihn dann mit dem Parameter style wählen");
        rDefaultStyleCaption = Caption(st, "Standard-Stil", 14, 190);
        rDefaultStyle = At(st, Dropdown(S(236)), 122, 190);
        tips.SetToolTip(rDefaultStyle, "Dieser Stil wird immer genommen, wenn im Chat kein anderer genannt wird");
        rStyleHint = Block(st, 14, 152, GRInner, 36);
    }

    private void BuildFilePage(Control d)
    {
        dLoad = MakeButton("Herunterladen", ThemeColors.AccentDark);
        dVerify = MakeButton("Prüfsumme prüfen", ThemeColors.Surface);
        tips.SetToolTip(dVerify, "SHA256 der Datei mit der bekannten Prüfsumme vergleichen (findet beschädigte Downloads)");
        dExplorer = MakeButton("Im Explorer zeigen", ThemeColors.Surface);
        dDelete = MakeButton("In den Papierkorb …", ThemeColors.Red);
        filePage = NewPage(d, dLoad, dVerify, dExplorer, dDelete);

        Card users = NewCard(filePage, "Genutzt von", 0, 0, GLW, GCardH);
        dUsers = At(users, new ListBox
        {
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = S(30), BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text,
            BorderStyle = BorderStyle.None, IntegralHeight = false,
        }, 14, 44, GInner, GCardH - 58);
        tips.SetToolTip(dUsers, "Doppelklick: Rezept, Figur bzw. Extra zeigen");

        Card source = NewCard(filePage, "Quelle", GRX, 0, GRW, GCardH);
        dSource = Block(source, 14, 44, GRInner, 480);
        dSource.ForeColor = ThemeColors.Text;
        dPage = At(source, new LinkLabel { AutoSize = false, AutoEllipsis = true, LinkColor = ThemeColors.Accent, ActiveLinkColor = ThemeColors.Text }, 14, 540, GRInner, 40);
    }

    private void BuildCharacterPage(Control d)
    {
        fSave = MakeButton("Speichern", ThemeColors.AccentDark);
        fDiscard = MakeButton("Verwerfen", ThemeColors.Surface);
        fFolder = MakeButton("Figur-Ordner öffnen", ThemeColors.Surface);
        fRemove = MakeButton("Entfernen …", ThemeColors.Red);
        characterPage = NewPage(d, fSave, fDiscard, fFolder, fRemove);

        Card c = NewCard(characterPage, "Figur", 0, 0, GLW, 320);
        int fw = GLW - GField - 14;
        Caption(c, "Anzeigename", 14, 44);
        fLabel = At(c, Input("Anzeigename", 0), GField, 44, fw, 32);
        Caption(c, "Aliase", 14, 84);
        fAliases = At(c, Input("weitere Namen, mit Komma getrennt", 0), GField, 84, fw, 32);
        Caption(c, "Alter", 14, 120);
        fAdult = At(c, MakeCheckBox("eindeutig erwachsen"), GField, 126);
        tips.SetToolTip(fAdult, "Nur dann darf die Figur in NSFW-Rezepten vorkommen.");
        Caption(c, "Geschlecht", GField + fw - 140 - 100, 120);
        fGender = At(c, Dropdown(S(140), ImageCatalog.Genders.Select(g => g.Label).ToArray()), GField + fw - 140, 120);
        tips.SetToolTip(fGender, "Daraus setzt der Bild-MCP die Personenzahl (1girl, 1boy, 2girls …).");
        Caption(c, "Beschreibung", 14, 156);
        fDescription = At(c, Multiline("Tags für Rezepte ohne passende LoRA, z. B. 1girl, short silver hair, green eyes", 2), GField, 160, fw, 0);
        Caption(c, "Outfits", 14, 214);
        fOutfits = At(c, Multiline("je Zeile:  name: tags   (standard: … wird automatisch gesetzt)", 4), GField, 218, fw, 0);
        foreach (TextBox t in new[] { fDescription, fOutfits }) t.TextChanged += (_, _) => ScrollWhenNeeded(t);

        Card img = NewCard(characterPage, "Referenzbild", GRX, 0, GRW, 320);
        fImage = At(img, new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, BackColor = ThemeColors.Surface }, 14, 44, GRInner, 262);
        fNoImage = Block(img, 14, 44, GRInner, 60);
        fImage.Click += (_, _) => RevealCharacterImage();
        fNoImage.Click += (_, _) => RevealCharacterImage();

        Card l = NewCard(characterPage, "LoRAs je Modell-Familie", 0, 336, GW, GCardH - 336);
        fLoras = At(l, new Panel { AutoScroll = true }, 14, 40, GW - 28, GCardH - 336 - 52);
    }

    private void BuildExtraPage(Control d)
    {
        xSave = MakeButton("Speichern", ThemeColors.AccentDark);
        xDiscard = MakeButton("Verwerfen", ThemeColors.Surface);
        xFolder = MakeButton("Extra-Ordner öffnen", ThemeColors.Surface);
        xRemove = MakeButton("Entfernen …", ThemeColors.Red);
        extraPage = NewPage(d, xSave, xDiscard, xFolder, xRemove);

        Card c = NewCard(extraPage, "Extra", 0, 0, GLW, 320);
        int fw = GLW - GField - 14;
        Caption(c, "Anzeigename", 14, 44);
        xLabel = At(c, Input("Anzeigename", 0), GField, 44, fw, 32);
        Caption(c, "Art", 14, 84);
        xKind = At(c, Dropdown(S(220)), GField, 84);
        Caption(c, "Beschreibung", 14, 124);
        xDescription = At(c, Multiline("Wofür? Hilft der KI beim Auswählen, z. B. „französisches Dienstmädchenkleid mit Rüschen“", 3), GField, 128, fw, 0);
        xDescription.TextChanged += (_, _) => ScrollWhenNeeded(xDescription);
        Caption(c, "Ersatz-Tags", 14, 204);
        xTags = At(c, Input("Tags für Familien ohne passende LoRA (leer = dann Fehlermeldung an die KI)", 0), GField, 204, fw, 32);

        Card chat = NewCard(extraPage, "Im Chat", GRX, 0, GRW, 320);
        xChat = Block(chat, 14, 44, GRInner, 262);

        Card l = NewCard(extraPage, "LoRAs je Modell-Familie", 0, 336, GW, GCardH - 336);
        xLoras = At(l, new Panel { AutoScroll = true }, 14, 40, GW - 28, GCardH - 336 - 52);
    }

    /// <summary>Reiter der Rezept-Karte umschalten (Inhalte liegen übereinander, nur die Sichtbarkeit wechselt).</summary>
    private void ShowRecipeTab(int nr)
    {
        recipeTab = nr;
        Freeze();
        try
        {
            rTabFiles.Visible = nr == 0;
            rTabSettings.Visible = nr == 1;
            rTabHint.Visible = nr == 2;
            for (int i = 0; i < 3; i++)
            {
                rTabs[i].BackColor = i == nr ? ThemeColors.AccentDark : ThemeColors.Surface;
                rTabs[i].FlatAppearance.BorderColor = i == nr ? ThemeColors.Accent : ThemeColors.Border;
            }
        }
        finally { Thaw(); }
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

    // ================================================================== Grafikspeicher eines Rezepts

    /// <summary>
    /// Karte „Grafikspeicher“: Grafikkarte und Urteil, ein Balken für den größten Schritt (Modell, VAE, Rechnen gegen den VRAM der
    /// Karte), darunter alle Schritte, die ComfyUI nacheinander lädt.
    /// </summary>
    private sealed class RecipeMemoryView : Control
    {
        private RecipeEstimate? e;
        private string gpuName = "";

        public RecipeMemoryView()
        {
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            BackColor = ThemeColors.Background;
        }

        public void Set(RecipeEstimate? estimate, string gpu)
        {
            e = estimate;
            gpuName = gpu;
            Invalidate();
        }

        private int S(int px) => (int)Math.Round(px * DeviceDpi / 96f);
        private static readonly Color VaeColor = Color.FromArgb(0x8A, 0x84, 0x99);
        private static readonly System.Globalization.CultureInfo De = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        private static string G(long b) => (b / 1073741824.0).ToString("0.0", De);

        public static Color FitColor(RecipeFit f) => f switch
        {
            RecipeFit.Fits => ThemeColors.Green, RecipeFit.Tight => ThemeColors.Yellow, RecipeFit.Offload => ThemeColors.Red, _ => ThemeColors.Dimmed,
        };

        protected override void OnPaint(PaintEventArgs pe)
        {
            if (e == null) return;
            Graphics g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var small = new Font(Font.FontFamily, Font.Size * 0.85f);
            using var bold = new Font(Font, FontStyle.Bold);
            var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

            // Grafikkarte links, Urteil rechts
            string verdict = (e.Fit == RecipeFit.Fits ? "✓ " : e.Fit == RecipeFit.Unknown ? "" : "⚠ ") + e.Verdict;
            int vw = TextRenderer.MeasureText(verdict, small).Width;
            TextRenderer.DrawText(g, gpuName, small, new Rectangle(0, 0, Width - vw - S(8), S(18)), ThemeColors.Dimmed, tf);
            TextRenderer.DrawText(g, verdict, small, new Rectangle(Width - vw, 0, vw, S(18)), FitColor(e.Fit), tf);

            // Balken: größter Schritt gegen den VRAM der Karte
            int labelW = S(52), sumW = S(92), h = S(14), y = S(30);
            var track = new Rectangle(labelW, y, Width - labelW - sumW, h);
            TextRenderer.DrawText(g, "VRAM", bold, new Rectangle(0, y - S(2), labelW, h + S(4)), ThemeColors.Text, TextFormatFlags.VerticalCenter);
            using var trackPath = Skin.RoundedRect(track, Skin.ControlRadius(this) > 0 ? h / 2f : 0);
            using (var b = new SolidBrush(ThemeColors.IsDark ? ThemeColors.Surface : ThemeColors.Border)) g.FillPath(b, trackPath);
            RecipeStage p = e.Peak;
            double scale = Math.Max(e.Total, p.Total) * 1.02;
            if (scale > 0)
            {
                g.SetClip(trackPath);
                float x = track.X;
                foreach (var (bytes, color) in new[] { (p.Weights, ThemeColors.Accent), (p.Vae, VaeColor), (p.Work, ThemeColors.Blue) })
                {
                    float w = (float)(bytes / scale * track.Width);
                    using var b = new SolidBrush(color);
                    g.FillRectangle(b, x, track.Y, w, h);
                    x += w;
                }
                if (e.Total > 0 && p.Total > e.Total)
                {
                    float gx = track.X + (float)(e.Total / scale * track.Width);
                    using var red = new SolidBrush(Color.FromArgb(120, ThemeColors.Red));
                    g.FillRectangle(red, gx, track.Y, x - gx, h);
                }
                g.ResetClip();
                if (e.Total > 0)
                {
                    float gx = track.X + (float)(e.Total / scale * track.Width);
                    using var border = new Pen(ThemeColors.Text, S(2));
                    g.DrawLine(border, gx, track.Y - S(2), gx, track.Bottom + S(2));
                }
            }
            string sum = e.Total > 0 ? $"{G(p.Total)} / {G(e.Total)} GB" : $"{G(p.Total)} GB";
            TextRenderer.DrawText(g, sum, small, new Rectangle(track.Right + S(6), y - S(2), sumW - S(6), h + S(4)),
                                  e.Total > 0 && p.Total > e.Total ? ThemeColors.Red : ThemeColors.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);

            // Legende
            int lx = labelW, ly = S(52);
            foreach (var (name, bytes, color) in new[] { ("Modell", p.Weights, ThemeColors.Accent), ("VAE", p.Vae, VaeColor), ("Rechnen", p.Work, ThemeColors.Blue) })
            {
                using var b = new SolidBrush(color);
                using var dot = Skin.RoundedRect(new RectangleF(lx, ly + S(4), S(10), S(10)), Skin.ControlRadius(this) > 0 ? S(3) : 0);
                g.FillPath(b, dot);
                string t = $"{name} {G(bytes)}";
                TextRenderer.DrawText(g, t, small, new Point(lx + S(14), ly + S(1)), ThemeColors.Dimmed);
                lx += S(22) + TextRenderer.MeasureText(t, small).Width;
            }

            // Schritte: der größte zählt
            int sy = S(82);
            TextRenderer.DrawText(g, "Größter Schritt zählt – ComfyUI lädt nacheinander:", small, new Rectangle(0, sy, Width, S(18)), ThemeColors.Dimmed, tf);
            sy += S(22);
            const int maxRows = 6;
            var rows = e.Stages.Count <= maxRows ? e.Stages : e.Stages.Take(maxRows - 1).ToList();
            int nr = 1;
            foreach (RecipeStage s in rows)
            {
                bool peak = ReferenceEquals(s, p);
                using var f = peak ? new Font(small, FontStyle.Bold) : new Font(small, FontStyle.Regular);
                Color c = peak ? ThemeColors.Text : ThemeColors.Dimmed;
                string val = G(s.Total) + " GB";
                int w = TextRenderer.MeasureText(val, f).Width;
                TextRenderer.DrawText(g, $"{nr++}. {s.Title}", f, new Rectangle(0, sy, Width - w - S(8), S(18)), c, tf);
                TextRenderer.DrawText(g, val, f, new Rectangle(Width - w, sy, w, S(18)), c, tf);
                sy += S(21);
            }
            if (rows.Count < e.Stages.Count)
            {
                TextRenderer.DrawText(g, $"… und {e.Stages.Count - rows.Count} weitere", small, new Rectangle(0, sy, Width, S(18)), ThemeColors.Dimmed, tf);
                sy += S(21);
            }
            TextRenderer.DrawText(g, "Schätzung aus den Dateigrößen (ca. 1 Megapixel bzw. Kachel). Ein Sprachmodell wird vorher entladen.",
                                  small, new Rectangle(0, Math.Max(sy + S(4), Height - S(36)), Width, S(36)), ThemeColors.Dimmed, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }
    }
}
