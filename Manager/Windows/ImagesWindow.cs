using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Local_AI_Manager;

/// <summary>
/// Fenster „ComfyUI“: Rezepte, Modelle, Figuren und Extras des Bild-MCP verwalten – vier Reiter links, rechts die Detailseite
/// im festen Raster (ImagesWindow.Layout.cs):
///   Rezepte  – Modelldateien, Grafikspeicher (passt es in den VRAM?), ein-/ausschalten, Standard, Sampler, Stile, Prompt-Hinweis
///   Modelle  – alle Dateien unter ComfyUI\models: wer sie nutzt, Quelle/Lizenz, laden, prüfen, löschen; neue per Adresse/Datei
///   Figuren  – Charakter-LoRAs: Namen, Auslösewörter, Stärke, Outfits; neue LoRA einrichten
///   Extras   – Stil-, Kleidungs-, Pose-LoRAs …
/// Eigene Rezept-Anpassungen stehen in ComfyUI-MCP\recipes.local.json; nach Änderungen startet der Bild-MCP neu.
/// </summary>
internal sealed partial class ImagesWindow : WindowBase
{
    private enum View { Recipes, Models, Characters, Extras }

    private abstract class Item { }
    private sealed class Header : Item { public string Text = ""; }
    private sealed class RecipeItem : Item { public CatalogRecipe R = null!; }
    private sealed class FileItem : Item { public CatalogFile D = null!; }
    private sealed class CharacterItem : Item { public CatalogCharacter F = null!; }
    private sealed class ExtraItem : Item { public CatalogExtra X = null!; }

    /// <summary>Ein Eintrag der Lade-Warteschlange (Download, Verschieben, Prüfen).</summary>
    private sealed record WorkItem(string Text, Func<IProgress<(long Read, long Total)>, CancellationToken, Task> Work, bool IsNew = true);

    private readonly Action restartImageMcp;
    private readonly ImageMcp imageMcp;
    private CancellationTokenSource? imageLoad;   // Bild der gerade gezeigten Figur
    private Image? veiledImage;                    // freizügige Vorschau, bis sie angeklickt wird
    private CatalogData data = new();
    private View view = View.Recipes;

    // links
    private readonly Button[] tabs = new Button[4];
    private readonly TextBox filter;
    private readonly ListBox list;
    private readonly Button linksA, linksB;
    private readonly Label headerInfo;
    private readonly Panel right;

    private List<(string Name, string Extra)> ownStyles = new();
    private readonly List<(CatalogSampler S, string Field, Control C)> samplerFields = new();
    private readonly List<(CatalogLora L, NumberBox Strength, TextBox Trigger, TextBox Source)> loraFields = new();
    private readonly List<(CatalogLora L, NumberBox Strength, TextBox Trigger, TextBox Source)> extraFields = new();

    // Grafikkarte und Schätzung je Rezept (für Liste und Karte „Grafikspeicher“)
    private GpuInfo? gpu;
    private readonly Dictionary<string, RecipeEstimate> estimates = new();

    // Lade-Leiste (links unter der Liste, nur während eines Auftrags)
    private readonly Panel loadStrip;
    private readonly Label loadText;
    private readonly ProgressLine loadBar;
    private readonly Button loadStop;
    private readonly Queue<WorkItem> queue = new();
    private CancellationTokenSource? running;

    private Item? current;
    private bool changed, filling, switching;
    private int lastSelection = -1;

    public ImagesWindow(Icon icon, Action restartImageMcp, ImageMcp imageMcp) : base("Local AI Manager – ComfyUI", icon)
    {
        this.restartImageMcp = restartImageMcp;
        this.imageMcp = imageMcp;
        // Feste Größe wie das Fenster „Modelle“: jede Karte hat ihren festen Platz, nichts verschiebt sich
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(S(1344), S(840));
        tips = Skin.Tip(new ToolTip());

        // ---------------- links: Reiter, Suche, Liste, Übersicht, Lade-Leiste, zwei Knöpfe
        var left = new Panel { Dock = DockStyle.Left, Width = S(360), Padding = new Padding(S(12), S(10), S(6), S(10)) };
        var tabBar = new TableLayoutPanel { Dock = DockStyle.Top, Height = S(46), ColumnCount = 4, RowCount = 1, Padding = new Padding(0, 0, 0, S(8)) };
        string[] names = { "Rezepte", "Modelle", "Figuren", "Extras" };
        for (int i = 0; i < 4; i++)
        {
            tabBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            var b = MakeButton(names[i], ThemeColors.Surface);
            b.AutoSize = false;
            b.Dock = DockStyle.Fill;
            b.Margin = new Padding(i == 0 ? 0 : S(3), 0, i == 3 ? 0 : S(3), 0);
            b.Padding = Padding.Empty;
            int nr = i;
            b.Click += (_, _) => SwitchView((View)nr);
            tabs[i] = b;
            tabBar.Controls.Add(b, i, 0);
        }
        filter = Input("Suchen …", S(100));
        filter.Dock = DockStyle.Top;
        var filterMargin = new Panel { Dock = DockStyle.Top, Height = filter.Height + S(8), Padding = new Padding(0, 0, 0, S(8)) };
        filterMargin.Controls.Add(filter);
        list = new ListBox
        {
            Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawVariable, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text,
            BorderStyle = BorderStyle.None, IntegralHeight = false,
        };
        // Übersicht (Anzahl Rezepte, Modelle, Figuren) unter der Liste; zu lang → „…“, voller Text als Tooltip
        headerInfo = new Label
        {
            Dock = DockStyle.Bottom, Height = S(26), AutoSize = false, AutoEllipsis = true, ForeColor = ThemeColors.Dimmed,
            Padding = new Padding(0, S(6), 0, 0), UseMnemonic = false,
        };
        headerInfo.TextChanged += (_, _) => tips.SetToolTip(headerInfo, headerInfo.Text);
        var leftButtons = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = S(46), ColumnCount = 2, RowCount = 1, Padding = new Padding(0, S(8), 0, 0) };
        leftButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        leftButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        linksA = MakeButton("", ThemeColors.AccentDark);
        linksB = MakeButton("", ThemeColors.Surface);
        foreach (Button b in new[] { linksA, linksB }) { b.AutoSize = false; b.Dock = DockStyle.Fill; }
        linksA.Margin = new Padding(0, 0, S(4), 0);
        linksB.Margin = new Padding(S(4), 0, 0, 0);
        leftButtons.Controls.Add(linksA, 0, 0);
        leftButtons.Controls.Add(linksB, 1, 0);

        // Lade-Leiste: Text, darunter Balken und „Abbrechen“ – schiebt nur die Liste etwas zusammen, rechts bleibt alles stehen
        loadStrip = new Panel { Dock = DockStyle.Bottom, Height = S(66), Padding = new Padding(0, S(8), 0, 0), Visible = false };
        loadText = new Label { Dock = DockStyle.Top, AutoSize = false, AutoEllipsis = true, Height = S(22), ForeColor = ThemeColors.Text, UseMnemonic = false };
        loadText.TextChanged += (_, _) => tips.SetToolTip(loadText, loadText.Text);
        loadBar = new ProgressLine { Dock = DockStyle.Fill, Maximum = 1000, Style = ProgressBarStyle.Continuous };
        loadStop = MakeButton("Abbrechen", ThemeColors.Surface);
        loadStop.Dock = DockStyle.Right;
        loadStop.AutoSize = false;
        loadStop.Width = S(100);
        var barArea = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, S(12), S(10), S(12)) };
        barArea.Controls.Add(loadBar);
        var loadRow = new Panel { Dock = DockStyle.Fill };
        loadRow.Controls.Add(barArea);
        loadRow.Controls.Add(loadStop);
        loadStrip.Controls.Add(loadRow);
        loadStrip.Controls.Add(loadText);

        // Reihenfolge: zuletzt hinzugefügt dockt außen – unten also Knöpfe, darüber Lade-Leiste, darüber die Übersicht
        left.Controls.Add(list);
        left.Controls.Add(filterMargin);
        left.Controls.Add(tabBar);
        left.Controls.Add(headerInfo);
        left.Controls.Add(loadStrip);
        left.Controls.Add(leftButtons);

        // ---------------- rechts: Detailseite im festen Raster
        right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, S(10), S(12), S(10)) };
        right.Controls.Add(BuildDetail());
        Controls.Add(right);
        Controls.Add(left);

        // ---------------- Ereignisse
        list.MeasureItem += (_, e) => e.ItemHeight = e.Index >= 0 && e.Index < list.Items.Count && list.Items[e.Index] is Header ? S(34) : S(50);
        list.DrawItem += DrawList;
        list.SelectedIndexChanged += (_, _) => SelectionChanged();
        filter.TextChanged += (_, _) => FillList();
        linksA.Click += async (_, _) => await LinksAAsync();
        linksB.Click += async (_, _) => await LinksBAsync();

        rFiles.DrawItem += DrawRecipeFile;
        rFiles.DoubleClick += (_, _) => { if (rFiles.SelectedItem is CatalogFile d) Jump(View.Models, d.Key); };
        rLoadMissing.Click += (_, _) => { if (current is RecipeItem rp) LoadMissing(data.FilesOf(rp.R).Where(d => !d.Exists)); };
        rOn.CheckedChanged += (_, _) => MarkChanged();
        rDefault.CheckedChanged += (_, _) => MarkChanged();
        rRecipeValues.Click += (_, _) => SamplerRecipeValues();
        rHint.TextChanged += (_, _) => { ScrollWhenNeeded(rHint); ShowHintInfo(); MarkChanged(); };
        rHintReset.Click += (_, _) => { if (current is RecipeItem { R: var r }) rHint.Text = Crlf(r.PromptHintRecipe); };
        rSave.Click += async (_, _) => await SaveRecipeAsync();
        rDiscard.Click += (_, _) => { if (current != null) Display(current); };
        rFolder.Click += (_, _) => { if (current is RecipeItem rp) InExplorer(rp.R.Folder); };

        dUsers.DrawItem += DrawUsers;
        dUsers.DoubleClick += (_, _) =>
        {
            if (dUsers.SelectedItem is CatalogRecipe r) Jump(View.Recipes, r.Name);
            else if (dUsers.SelectedItem is CatalogCharacter f) Jump(View.Characters, f.Name);
            else if (dUsers.SelectedItem is CatalogExtra x) Jump(View.Extras, "x:" + x.Name);
        };
        dPage.LinkClicked += (_, _) => { if (dPage.Tag is string u) Open(u); };
        dLoad.Click += (_, _) => { if (current is FileItem dp) LoadMissing(new[] { dp.D }); };
        dVerify.Click += (_, _) => { if (current is FileItem dp) Check(dp.D); };
        dExplorer.Click += (_, _) => { if (current is FileItem dp) InExplorer(dp.D.FullPath); };
        dDelete.Click += async (_, _) => await DeleteFileAsync();

        foreach (Control c in new Control[] { fLabel, fAliases, fDescription, fOutfits }) c.TextChanged += (_, _) => MarkChanged();
        fAdult.CheckedChanged += (_, _) => MarkChanged();
        fGender.SelectedIndexChanged += (_, _) => MarkChanged();
        fSave.Click += async (_, _) => await SaveCharacterAsync();
        fDiscard.Click += (_, _) => { if (current != null) Display(current); };
        fFolder.Click += (_, _) => { if (current is CharacterItem fp) InExplorer(fp.F.Folder); };
        fRemove.Click += async (_, _) => await RemoveCharacterAsync();

        foreach (Control c in new Control[] { xLabel, xDescription, xTags }) c.TextChanged += (_, _) => MarkChanged();
        xKind.SelectedIndexChanged += (_, _) => MarkChanged();
        xSave.Click += async (_, _) => await SaveExtraAsync();
        xDiscard.Click += (_, _) => { if (current != null) Display(current); };
        xFolder.Click += (_, _) => { if (current is ExtraItem xp) InExplorer(xp.X.Folder); };
        xRemove.Click += async (_, _) => await RemoveExtraAsync();

        rAddStyle.Click += (_, _) => AddStyle();
        rDefaultStyle.SelectedIndexChanged += (_, _) => MarkChanged();
        rCopy.Click += async (_, _) => await CopyRecipeAsync();
        rRemove.Click += async (_, _) => await RemoveRecipeAsync();

        loadStop.Click += (_, _) => { queue.Clear(); running?.Cancel(); };
        Shown += async (_, _) =>
        {
            SwitchView(view, false);
            ShowRecipeTab(0);
            gpu = await SystemInfo.GpuAsync();
            await ReloadAsync();
        };
    }

    /// <summary>Gleich beim Öffnen einen Reiter zeigen (z. B. „Modelle“).</summary>
    public void StartView(string name)
    {
        if (Enum.TryParse(name, out View a)) view = a;
    }

    // ================================================================== Aufbau-Helfer

    private LinkLabel Link(string t) => new() { Text = t, AutoSize = true, LinkColor = ThemeColors.Accent, ActiveLinkColor = ThemeColors.Text };
    private CheckBox MakeCheckBox(string t) => new() { Text = t, AutoSize = true, ForeColor = ThemeColors.Text };

    /// <summary>Zeilenenden fürs Textfeld (recipe.json hat \n, das Feld braucht \r\n).</summary>
    private static string Crlf(string t) => t.Replace("\r\n", "\n").Replace("\n", "\r\n");

    /// <summary>"civitai.com/models/123 (…), Stärke …" → "https://civitai.com/models/123"; null, wenn keine Adresse drinsteht.</summary>
    private static string? CivitaiUrl(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, @"(?:https?://)?(?:www\.)?(civitai\.(?:com|green)/[^\s,;)]+|huggingface\.co/[^\s,;)]+)");
        return m.Success ? "https://" + m.Groups[1].Value : null;
    }

    private static void Report(Label l, string text, Color color)
    {
        l.Text = text;
        l.ForeColor = color;
    }

    /// <summary>Schätzung des Grafikspeichers je Rezept (zwischengespeichert, bis neu eingelesen wird).</summary>
    private RecipeEstimate EstimateOf(CatalogRecipe r)
    {
        if (!estimates.TryGetValue(r.Name, out RecipeEstimate? e)) estimates[r.Name] = e = RecipeMemory.Estimate(data, r, gpu);
        return e;
    }

    // ================================================================== Laden & Liste

    private async Task ReloadAsync(string? selection = null)
    {
        selection ??= Key(current);
        headerInfo.Text = "lese Rezepte und Modelle …";
        try { data = await ImageCatalog.ReadAsync(); }
        catch (Exception ex) { headerInfo.Text = ex.Message; headerInfo.ForeColor = ThemeColors.Red; return; }
        if (IsDisposed) return;
        long sum = data.Files.Values.Where(d => d.Exists).Sum(d => d.Size);
        int missing = data.Missing.Count();
        headerInfo.ForeColor = ThemeColors.Dimmed;
        headerInfo.Text = $"{data.Recipes.Count} Rezepte ({data.Recipes.Count(r => r.Disabled)} aus)  ·  {data.Files.Values.Count(d => d.Exists)} Modelle, {Gb(sum)}" +
                        (missing > 0 ? $"  ·  {missing} fehlen" : "") + $"  ·  {data.Characters.Count} Figuren";
        current = null;
        changed = false;
        estimates.Clear();
        FillList(selection);
    }

    private static string? Key(Item? p) => p switch
    {
        RecipeItem r => r.R.Name, FileItem d => d.D.Key, CharacterItem f => f.F.Name, ExtraItem x => "x:" + x.X.Name, _ => null,
    };

    private void SwitchView(View a, bool fill = true)
    {
        if (fill && !DiscardOk()) return;
        view = a;
        for (int i = 0; i < 4; i++)
        {
            tabs[i].BackColor = i == (int)a ? ThemeColors.AccentDark : ThemeColors.Surface;
            tabs[i].FlatAppearance.BorderColor = i == (int)a ? ThemeColors.Accent : ThemeColors.Border;
        }
        (linksA.Text, linksB.Text) = a switch
        {
            View.Recipes => ("Alle fehlenden laden", "Rezepte-Ordner"),
            View.Models => ("+ Von Adresse …", "+ Datei …"),
            View.Characters => ("+ Von Civitai …", "+ LoRA-Datei …"),
            _ => ("+ Von Civitai …", "Extras-Ordner"),
        };
        filter.Text = "";
        changed = false;
        if (fill) FillList();
    }

    private void FillList(string? selection = null)
    {
        selection ??= Key(current);
        string f = filter.Text.Trim();
        bool Fits(params string?[] t) => f.Length == 0 || t.Any(x => x?.Contains(f, StringComparison.OrdinalIgnoreCase) == true);
        var entries = new List<Item>();
        switch (view)
        {
            case View.Recipes:
                foreach (var g in data.Recipes.Where(r => Fits(r.Name, r.Title, r.Model, r.Area)).GroupBy(r => r.Area))
                {
                    entries.Add(new Header { Text = $"{g.Key.ToUpperInvariant().Replace('_', ' ')}  ·  {g.Count()}" });
                    entries.AddRange(g.OrderBy(r => r.Disabled).ThenByDescending(r => r.IsDefault).ThenBy(r => r.Name).Select(r => new RecipeItem { R = r }));
                }
                linksA.Enabled = data.Missing.Any(d => d.Url != null) && running == null;
                break;
            case View.Models:
                foreach (var g in data.Files.Values.Where(d => Fits(d.FileName, d.Folder)).GroupBy(d => d.Folder).OrderBy(g => g.Key))
                {
                    entries.Add(new Header { Text = $"{g.Key.ToUpperInvariant()}  ·  {Gb(g.Where(d => d.Exists).Sum(d => d.Size))}" });
                    entries.AddRange(g.OrderBy(d => d.Exists).ThenBy(d => d.FileName, StringComparer.OrdinalIgnoreCase).Select(d => new FileItem { D = d }));
                }
                linksA.Enabled = running == null;
                break;
            case View.Characters:
                // immer nach dem Anzeigenamen sortiert
                entries.AddRange(data.Characters.Where(x => Fits(x.Name, x.Label)).OrderBy(x => Label(x.Label, x.Name), StringComparer.CurrentCultureIgnoreCase)
                                                .Select(x => new CharacterItem { F = x }));
                linksA.Enabled = true;
                break;
            default:
                foreach (var g in data.Extras.Where(x => Fits(x.Name, x.Label, x.Kind)).GroupBy(x => x.Kind).OrderBy(g => g.Key))
                {
                    entries.Add(new Header { Text = $"{(data.ExtraKinds.GetValueOrDefault(g.Key) ?? g.Key).ToUpperInvariant()}  ·  {g.Count()}" });
                    // je Art nach dem Anzeigenamen sortiert
                    entries.AddRange(g.OrderBy(x => Label(x.Label, x.Name), StringComparer.CurrentCultureIgnoreCase).Select(x => new ExtraItem { X = x }));
                }
                linksA.Enabled = true;
                break;
        }
        switching = true;
        list.BeginUpdate();
        list.Items.Clear();
        foreach (Item p in entries) list.Items.Add(p);
        list.EndUpdate();
        int i = selection == null ? -1 : entries.FindIndex(p => Key(p) == selection);   // null passt sonst auf die erste Überschrift
        if (i < 0) i = entries.FindIndex(p => p is not Header);
        lastSelection = -1;
        switching = false;
        if (i >= 0) list.SelectedIndex = i;
        else
        {
            current = null;
            Freeze();
            foreach (Control c in new Control[] { recipePage, filePage, characterPage, extraPage }) c.Visible = false;
            foreach (Label l in new[] { title, subtitle, usage, warning, status }) l.Text = "";
            chips.Controls.Clear();
            Thaw();
        }
    }

    /// <summary>Anzeigename, sonst der interne Name.</summary>
    private static string Label(string label, string name) => label.Trim().Length > 0 ? label : name;

    private void Jump(View a, string key)
    {
        if (!DiscardOk()) return;
        changed = false;
        SwitchView(a, false);
        FillList(key);
    }

    private bool DiscardOk() =>
        !changed || MessageBox.Show(this, "Die Änderungen sind noch nicht gespeichert. Verwerfen?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    private void SelectionChanged()
    {
        if (switching) return;
        int i = list.SelectedIndex;
        if (i < 0 || i >= list.Items.Count) return;
        if (list.Items[i] is Header || (i != lastSelection && !DiscardOk()))
        {
            switching = true;
            list.SelectedIndex = lastSelection >= 0 && lastSelection < list.Items.Count ? lastSelection : -1;
            switching = false;
            return;
        }
        lastSelection = i;
        Display((Item)list.Items[i]);
    }

    private void DrawList(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= list.Items.Count) return;
        object item = list.Items[e.Index];
        if (item is Header k) { DrawHeader(e, k.Text); return; }
        bool selected = (e.State & DrawItemState.Selected) != 0;
        switch (item)
        {
            case RecipeItem { R: var r }:
            {
                int missing = data.FilesOf(r).Count(d => !d.Exists) + r.MissingNodes.Count;
                bool adjusted = r.Sampler.Any(s => s.Local.Count > 0) || r.OwnPromptHint;
                string z2 = $"{r.Name}" + (r.IsDefault ? "  ·  ★ Standard" : "") + (adjusted ? "  ·  angepasst" : "") + (r.Nsfw ? "  ·  NSFW" : "");
                // rechts: aus / fehlende Dateien / geschätzter Grafikspeicher (grün passt, gelb knapp, rot lagert aus)
                RecipeEstimate est = EstimateOf(r);
                string right = r.Disabled ? "aus" : missing > 0 ? $"fehlt {missing}" : $"{Gb(est.Peak.Total)} {est.Short}".Trim();
                Color color = r.Disabled ? ThemeColors.Dimmed : missing > 0 ? ThemeColors.Red : RecipeMemoryView.FitColor(est.Fit);
                DrawEntry(e, selected, r.Title.Length > 0 ? r.Title : r.Name, z2, right, color, missing > 0 && !r.Disabled ? ThemeColors.Red : Color.Empty);
                break;
            }
            case FileItem { D: var d }:
            {
                string usage2 = !d.Exists ? (d.Url != null ? "fehlt – Quelle bekannt" : "fehlt – keine Quelle")
                               : d.Internal ? "ComfyUI intern"
                               : d.Purpose != null ? d.Purpose
                               : d.Recipes.Count > 0 ? $"{d.Recipes.Count} Rezept{(d.Recipes.Count == 1 ? "" : "e")}" + (d.Characters.Count > 0 ? $" · Figur {string.Join(", ", d.Characters)}" : "")
                               : d.Characters.Count > 0 ? "Figur " + string.Join(", ", d.Characters)
                               : d.Extras.Count > 0 ? "Extra " + string.Join(", ", d.Extras) : "ungenutzt";
                string sub = d.FileName.Contains('/') ? d.FileName[..d.FileName.LastIndexOf('/')] + "/  ·  " : "";
                Color entry = !d.Exists ? ThemeColors.Red : !d.Used && !d.Internal ? ThemeColors.Yellow : Color.Empty;
                DrawEntry(e, selected, d.Name, sub + usage2, d.Size > 0 ? Gb(d.Size) : "", d.Exists ? ThemeColors.Dimmed : ThemeColors.Red, entry);
                break;
            }
            case CharacterItem { F: var f }:
            {
                bool missing = f.Loras.Any(l => !l.Exists);
                string z2 = f.Loras.Count == 0 ? "keine LoRA – nur Beschreibung" : string.Join(", ", f.Loras.Select(l => l.Family)) + (missing ? "  ·  LoRA fehlt" : "");
                DrawEntry(e, selected, Label(f.Label, f.Name), z2, f.Name, ThemeColors.Dimmed, missing ? ThemeColors.Red : Color.Empty);
                break;
            }
            case ExtraItem { X: var x }:
            {
                bool missing = x.Loras.Any(l => !l.Exists);
                string z2 = x.Loras.Count == 0 ? "keine LoRA" : string.Join(", ", x.Loras.Select(l => l.Family)) + (missing ? "  ·  LoRA fehlt" : "");
                DrawEntry(e, selected, Label(x.Label, x.Name), z2, x.Name, ThemeColors.Dimmed, missing ? ThemeColors.Red : Color.Empty);
                break;
            }
        }
    }

    // ================================================================== Anzeigen

    private void Display(Item p)
    {
        current = p;
        filling = true;
        Freeze();
        try
        {
            recipePage.Visible = p is RecipeItem;
            filePage.Visible = p is FileItem;
            characterPage.Visible = p is CharacterItem;
            extraPage.Visible = p is ExtraItem;
            chips.Controls.Clear();
            usage.Text = warning.Text = "";
            switch (p)
            {
                case RecipeItem rp: ShowRecipe(rp.R); break;
                case FileItem dp: ShowFile(dp.D); break;
                case CharacterItem fp: ShowCharacter(fp.F); break;
                case ExtraItem xp: ShowExtra(xp.X); break;
            }
        }
        finally
        {
            filling = false;
            Thaw();
        }
        changed = false;
        rSave.Enabled = rDiscard.Enabled = fSave.Enabled = fDiscard.Enabled = xSave.Enabled = xDiscard.Enabled = false;
        ClearMarker(right);
    }

    private void MarkChanged()
    {
        if (filling) return;
        changed = true;
        rSave.Enabled = rDiscard.Enabled = fSave.Enabled = fDiscard.Enabled = xSave.Enabled = xDiscard.Enabled = true;
    }

    // ---------------------------------------------------------------- Rezept

    private void ShowRecipe(CatalogRecipe r)
    {
        title.Text = r.Title.Length > 0 ? r.Title : r.Name;
        subtitle.Text = $"{r.Name}  ·  Bereich {r.Area}";
        chips.Controls.Add(Chip(r.Family, ThemeColors.Text, "Modell-Familie"));
        chips.Controls.Add(Chip("Stufe " + (r.Tier switch { "fast" => "schnell", "mobile" => "mobil", var t => t }), ThemeColors.Text,
                                r.Tier switch { "high" => "2K bis 8K, dauert länger", "mobile" => "für Grafikkarten mit 6 GB (Notebook), nur auf Wunsch", _ => null }));
        chips.Controls.Add(r.Status == "tested" ? Chip("getestet ✓", ThemeColors.Green) : Chip(r.Status switch { "" or "untested" => "ungetestet", "planned" => "geplant", var s => s }, ThemeColors.Dimmed));
        if (r.InputImage) chips.Controls.Add(Chip("braucht Eingabebild", ThemeColors.Blue));
        if (r.Nsfw) chips.Controls.Add(Chip("NSFW", ThemeColors.Red, "Nur über das Werkzeug bild_nsfw und nur mit erwachsenen Figuren"));
        if (r.IsDefault) chips.Controls.Add(Chip("★ Standard", ThemeColors.Yellow, "Wird genommen, wenn im Chat kein Rezept genannt ist"));
        if (r.Disabled) chips.Controls.Add(Chip("ausgeschaltet", ThemeColors.Dimmed));
        if (r.OwnPromptHint) chips.Controls.Add(Chip("eigener Prompt-Hinweis", ThemeColors.Accent, "Der Prompt-Hinweis kommt aus recipes.local.json statt aus recipe.json"));
        usage.Text = r.Usage;
        if (r.MissingNodes.Count > 0)
            warning.Text = "Es fehlen ComfyUI-Zusatzknoten: " + string.Join(", ", r.MissingNodes) + " (Local AI Manager verknüpft eigene Knoten beim Start; andere über den ComfyUI-Manager installieren).";
        rHint.Text = Crlf(r.PromptHint);
        ShowHintInfo();
        RecipeEstimate est = EstimateOf(r);
        rMemory.Set(est, gpu == null ? (SystemInfo.NvidiaMissing ? "keine NVIDIA-Karte" : "Grafikkarte unbekannt")
                                     : $"{System.Text.RegularExpressions.Regex.Replace(gpu.Name, @"^(NVIDIA\s+)?(GeForce\s+)?", "")} · {gpu.VramTotalMb / 1024.0:0.0} GB");

        rFiles.Items.Clear();
        List<CatalogFile> files = data.FilesOf(r).ToList();
        foreach (CatalogFile d in files) rFiles.Items.Add(d);
        List<CatalogFile> missing = files.Where(d => !d.Exists).ToList();
        rFilesInfo.Text = $"zusammen {Gb(files.Sum(d => d.Size))}" + (missing.Count > 0 ? $"  ·  es fehlen {missing.Count} ({Gb(missing.Sum(d => d.Size))})" : "  ·  alles da");
        rFilesInfo.ForeColor = missing.Count > 0 ? ThemeColors.Red : ThemeColors.Dimmed;
        rLoadMissing.Visible = missing.Count > 0;
        rLoadMissing.Enabled = missing.Any(d => d.Url != null) && running == null;

        rOn.Checked = !r.Disabled;
        rDefault.Text = $"Standard im Bereich „{r.Area}“";
        rDefault.Checked = r.IsDefault;
        BuildSampler(r);
        ownStyles = r.OwnStyles.Select(n => (n, n)).ToList();
        BuildStyles(r);
        rDefaultStyle.SelectedIndex = r.DefaultStyle == r.DefaultStyleRecipe ? 0
            : r.DefaultStyle.Length == 0 ? 1 : Math.Max(0, rDefaultStyle.Items.IndexOf(r.DefaultStyle));
        rRemove.Visible = r.IsOwn;
        Report(status, "", ThemeColors.Dimmed);
    }

    /// <summary>Unter dem Prompt-Hinweis: eigene Fassung oder Text aus recipe.json; „Text aus dem Rezept“ nur bei eigener Fassung.</summary>
    private void ShowHintInfo()
    {
        if (current is not RecipeItem { R: var r }) return;
        bool own = Lf(rHint.Text) != Lf(r.PromptHintRecipe);
        Report(rHintInfo, own ? "Eigene Fassung – wird in recipes.local.json gespeichert." : "Text aus recipe.json – hier bearbeiten, dann „Speichern“.",
               own ? ThemeColors.Yellow : ThemeColors.Dimmed);
        rHintReset.Enabled = own;
    }

    private static string Lf(string t) => t.Replace("\r\n", "\n").Trim();

    private void BuildSampler(CatalogRecipe r)
    {
        rSampler.SuspendLayout();
        rSampler.Controls.Clear();
        rSampler.RowStyles.Clear();
        samplerFields.Clear();
        string[] columns = { "Knoten", "Schritte", "CFG", "Sampler", "Scheduler", "Denoise" };
        for (int c = 0; c < columns.Length; c++)
            rSampler.Controls.Add(new Label { Text = columns[c], AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, 0, S(6), S(2)) }, c, 0);
        bool multipleWf = r.Sampler.Select(s => s.Workflow).Distinct().Count() > 1;
        int textLine = 1;
        foreach (CatalogSampler s in r.Sampler)
        {
            // Haupt-Workflow ohne Vorsilbe, Varianten (workflow_photo.json) mit "photo: "
            string name = (multipleWf && s.Workflow != "workflow.json" ? Path.GetFileNameWithoutExtension(s.Workflow).Replace("workflow_", "") + ": " : "") + Short(s.NodeType) + " " + s.Id;
            var l = new Label { Text = name, AutoSize = true, ForeColor = ThemeColors.Text, Anchor = AnchorStyles.Left, Margin = new Padding(0, S(3), S(10), S(3)) };
            Skin.Tip(new ToolTip()).SetToolTip(l, $"{s.NodeType} (Knoten {s.Id} in {s.Workflow})");
            rSampler.Controls.Add(l, 0, textLine);
            int column = 1;
            foreach (string fieldControl in new[] { "steps", "cfg", "sampler_name", "scheduler", "denoise" })
            {
                if (s.Values.TryGetValue(fieldControl, out object? original))
                {
                    object val = s.Local.GetValueOrDefault(fieldControl) ?? original;
                    Control c = Field(fieldControl, val);
                    c.Anchor = AnchorStyles.Left;
                    c.Margin = new Padding(0, S(2), S(6), S(2));
                    Mark(c, s, fieldControl);
                    if (c is NumberBox n) n.ValueChanged += (_, _) => { Mark(c, s, fieldControl); MarkChanged(); };
                    else c.TextChanged += (_, _) => { Mark(c, s, fieldControl); MarkChanged(); };
                    rSampler.Controls.Add(c, column, textLine);
                    samplerFields.Add((s, fieldControl, c));
                }
                column++;
            }
            textLine++;
        }
        if (r.Sampler.Count == 0)
            rSampler.Controls.Add(new Label { Text = "Dieses Rezept hat keine einstellbaren Sampler-Werte.", AutoSize = true, ForeColor = ThemeColors.Dimmed }, 0, 1);
        rSampler.ResumeLayout();
        rRecipeValues.Enabled = r.Sampler.Any(s => s.Local.Count > 0);
    }

    private static string Short(string type) => type switch
    {
        "KSamplerSelect" => "Sampler", "CFGGuider" => "CFG", "KSamplerAdvanced" => "KSampler+", _ => type.Replace("Scheduler", "Sched."),
    };

    private Control Field(string fieldControl, object val)
    {
        double z = val is double d ? d : double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p) ? p : 0;
        switch (fieldControl)
        {
            case "steps":
            {
                var n = Number(1, 500);
                n.Width = S(64);
                n.Value = (decimal)Math.Clamp(z, 1, 500);
                return n;
            }
            case "cfg":
            case "denoise":
            {
                var n = Number(0, fieldControl == "cfg" ? 50 : 1);
                n.DecimalPlaces = 2;
                n.Increment = fieldControl == "cfg" ? 0.5m : 0.05m;
                n.Width = S(70);
                n.Value = (decimal)Math.Clamp(z, 0, fieldControl == "cfg" ? 50 : 1);
                return n;
            }
            default:
            {
                var c = new ThemedComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = S(fieldControl == "sampler_name" ? 120 : 100), BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text, FlatStyle = FlatStyle.Flat };
                c.Items.AddRange(fieldControl == "sampler_name" ? ImageCatalog.Sampler : ImageCatalog.Scheduler);
                c.Text = val.ToString();
                return c;
            }
        }
    }

    private static object FieldValue(string fieldControl, Control c) => c is NumberBox n ? (object)(double)n.Value : c.Text.Trim();

    private static bool Same(object a, object b) =>
        a is double x && b is double y ? Math.Abs(x - y) < 1e-6 : string.Equals(a.ToString(), b.ToString(), StringComparison.Ordinal);

    /// <summary>Eigene Werte gelb, Rezeptwerte normal.</summary>
    private static void Mark(Control c, CatalogSampler s, string fieldControl) =>
        c.ForeColor = Same(FieldValue(fieldControl, c), s.Values[fieldControl]) ? ThemeColors.Text : ThemeColors.Yellow;

    private void SamplerRecipeValues()
    {
        foreach (var (s, fieldControl, c) in samplerFields)
        {
            object o = s.Values[fieldControl];
            if (c is NumberBox n) n.Value = Math.Clamp((decimal)(o is double d ? d : 0), n.Minimum, n.Maximum);
            else c.Text = o.ToString();
        }
    }

    private async Task SaveRecipeAsync()
    {
        if (current is not RecipeItem { R: var r }) return;
        try
        {
            var nodes = new Dictionary<(string, string), Dictionary<string, object>>();
            foreach (var (s, fieldControl, c) in samplerFields)
            {
                object w = FieldValue(fieldControl, c);
                if (w is string t && t.Length == 0) continue;
                var k = nodes.TryGetValue((s.Workflow, s.Id), out var exists) ? exists : nodes[(s.Workflow, s.Id)] = new();
                if (!Same(w, s.Values[fieldControl])) k[fieldControl] = w;
            }
            bool? isDefault = rDefault.Checked == r.DefaultRecipe ? null : rDefault.Checked;
            string? stdStyle = rDefaultStyle.SelectedIndex switch { <= 0 => null, 1 => "", _ => rDefaultStyle.SelectedItem as string };
            bool likeRecipe = stdStyle == null || stdStyle == r.DefaultStyleRecipe;
            // eigener Prompt-Hinweis nur, wenn er vom Text in recipe.json abweicht (leer = der aus recipe.json)
            string hint = Lf(rHint.Text);
            string? promptHint = hint.Length == 0 || hint == Lf(r.PromptHintRecipe) ? null : hint;
            ImageCatalog.SaveOverride(r.Name, !rOn.Checked, isDefault, nodes,
                ownStyles.Select(x => (x.Name, x.Extra, (double?)null)).ToList(), stdStyle, likeRecipe, promptHint);
            if (rDefault.Checked && !r.IsDefault) ImageCatalog.DefaultExclusive(data, r);
            changed = false;
            restartImageMcp();
            await ReloadAsync(r.Name);
            Report(status, "Gespeichert in ComfyUI-MCP\\recipes.local.json – der Bild-MCP ist neu gestartet (im Chat ggf. die Werkzeugliste neu laden).", ThemeColors.Green);
        }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); }
    }

    /// <summary>Stil-Chips (eigene mit ✕), Auswahl passender Stil-Extras, Standard-Stil.</summary>
    private void BuildStyles(CatalogRecipe r)
    {
        bool was = filling;
        filling = true;
        try
        {
            rStyles.Controls.Clear();
            var own = ownStyles.Select(x => x.Name).ToHashSet();
            var fromRecipe = r.Styles.Where(x => !own.Contains(x)).ToList();
            rRecipeStyles.Text = fromRecipe.Count > 0 ? "aus dem Rezept: " + string.Join(", ", fromRecipe) : "aus dem Rezept: keine";
            foreach (var (name, extra) in ownStyles)
            {
                var c = Chip(name + "  ✕", ThemeColors.Accent, "Eigener Stil (Extra „" + extra + "“) – klicken zum Entfernen");
                c.Cursor = Cursors.Hand;
                string n = name;
                c.Click += (_, _) => { ownStyles.RemoveAll(x => x.Name == n); BuildStyles(r); MarkChanged(); };
                rStyles.Controls.Add(c);
            }
            rStyles.Visible = rStyles.Controls.Count > 0;

            rNewStyle.Items.Clear();
            foreach (CatalogExtra x in data.Extras.Where(x => x.Kind == "style" && x.Loras.Any(l => l.Family == r.Family && l.Exists) && !own.Contains(x.Name) && !r.Styles.Contains(x.Name)))
                rNewStyle.Items.Add(new ExtraChoice(x));
            rNewStyle.Visible = rAddStyle.Visible = rNewStyle.Items.Count > 0;
            if (rNewStyle.Items.Count > 0) rNewStyle.SelectedIndex = 0;
            rStyleHint.Text = rNewStyle.Items.Count > 0 ? ""
                : $"Keine (weiteren) Stil-Extras für {r.Family}. Reiter „Extras“ → „+ Von Civitai …“ mit Art „Stil“.";

            object? old = rDefaultStyle.SelectedItem;
            rDefaultStyle.Items.Clear();
            rDefaultStyle.Items.Add(r.DefaultStyleRecipe.Length > 0 ? $"wie im Rezept ({r.DefaultStyleRecipe})" : "wie im Rezept (ohne)");
            rDefaultStyle.Items.Add("ohne");
            foreach (string st in r.Styles.Where(x => !own.Contains(x)).Concat(ownStyles.Select(x => x.Name)).Distinct()) rDefaultStyle.Items.Add(st);
            rDefaultStyle.SelectedIndex = old != null && rDefaultStyle.Items.Contains(old) ? rDefaultStyle.Items.IndexOf(old) : 0;
        }
        finally { filling = was; }
    }

    private sealed record ExtraChoice(CatalogExtra X)
    {
        public override string ToString() => $"{X.Label}  ({X.Name})";
    }

    private void AddStyle()
    {
        if (current is not RecipeItem { R: var r } || rNewStyle.SelectedItem is not ExtraChoice w) return;
        ownStyles.Add((w.X.Name, w.X.Name));
        BuildStyles(r);
        MarkChanged();
        Report(status, $"Stil „{w.X.Name}“ hinzugefügt – „Speichern“ übernimmt ihn. Im Chat: stil = {w.X.Name}, oder als Standard-Stil immer.", ThemeColors.Dimmed);
    }

    private async Task CopyRecipeAsync()
    {
        if (current is not RecipeItem { R: var r }) return;
        if (changed) { Report(status, "Bitte erst speichern oder verwerfen – kopiert wird der gespeicherte Stand.", ThemeColors.Yellow); return; }
        string[] t = r.Name.Split('-');
        string basis = t.Length >= 3 ? $"{t[0]}-{string.Join("-", t[1..^1])}_eigen-{t[^1]}" : r.Name + "-eigen";
        string suggestion = basis;
        for (int i = 2; data.Recipes.Any(x => x.Name == suggestion); i++) suggestion = basis.Replace("_eigen", "_eigen" + i);
        using var d = new CopyDialog(Icon!, suggestion, r.Title + " (eigen)", r.Usage, r.Sampler.Any(s => s.Local.Count > 0) || r.OwnStyles.Count > 0 || r.DefaultStyle != r.DefaultStyleRecipe || r.OwnPromptHint);
        if (d.ShowDialog(this) != DialogResult.OK) return;
        if (data.Recipes.Any(x => x.Name == d.RecipeName)) { Report(status, $"„{d.RecipeName}“ gibt es schon.", ThemeColors.Red); return; }
        try
        {
            ImageCatalog.CopyRecipe(r, d.RecipeName, d.Title, d.Usage, d.Overrides);
            restartImageMcp();
            await ReloadAsync(d.RecipeName);
            Report(status, $"Eigenes Rezept „{d.RecipeName}“ angelegt (Ordner recipes\\{d.RecipeName}). Der Bild-MCP bietet es im Bereich „{r.Area}“ an.", ThemeColors.Green);
        }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); }
    }

    private async Task RemoveRecipeAsync()
    {
        if (current is not RecipeItem { R: var r } || !r.IsOwn) return;
        if (MessageBox.Show(this, $"Eigenes Rezept „{r.Name}“ entfernen (Ordner in den Papierkorb)?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        try
        {
            ToRecycleBin(r.Folder);
            ImageCatalog.SaveOverride(r.Name, false, null, new(), new(), null, true);
            changed = false;
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); }
    }

    /// <summary>Name, Titel und Zweck für ein kopiertes Rezept.</summary>
    private sealed class CopyDialog : WindowBase
    {
        private readonly TextBox name, title, usage;
        private readonly CheckBox overrides;
        public string RecipeName => name.Text.Trim().ToLowerInvariant();
        public string Title => title.Text.Trim();
        public string Usage => usage.Text.Trim();
        public bool Overrides => overrides.Checked;

        public CopyDialog(Icon icon, string suggestion, string t, string w, bool hasOverrides) : base("Rezept kopieren", icon)
        {
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(S(18));
            name = Input("modell-zweck-stufe", S(420));
            name.Text = suggestion;
            title = Input("Titel", S(420));
            title.Text = t;
            usage = Input("Wofür? (sieht die KI bei der Auswahl)", S(560));
            usage.Multiline = true;
            usage.Height = usage.Font.Height * 3 + S(10);
            usage.Text = w;
            overrides = new CheckBox { Text = "Eigene Anpassungen (Sampler-Werte, Stile, Standard-Stil, Prompt-Hinweis) fest übernehmen", AutoSize = true, Checked = hasOverrides, ForeColor = ThemeColors.Text, Margin = new Padding(0, S(8), 0, 0) };
            var error = new Label { AutoSize = true, ForeColor = ThemeColors.Red, Margin = new Padding(0, S(6), 0, 0) };
            var ok = MakeButton("Kopieren", ThemeColors.AccentDark);
            var cancelButton = MakeButton("Abbrechen", ThemeColors.Surface);
            ok.Click += (_, _) =>
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(RecipeName, @"^[a-z0-9][a-z0-9_]*(-[a-z0-9_]+){2,}$"))
                { error.Text = "Name: modell-zweck-stufe, nur a–z, 0–9 und _ (z. B. illustrious-anime_iwamushi-normal)."; return; }
                if (Title.Length == 0) { error.Text = "Bitte einen Titel angeben."; return; }
                DialogResult = DialogResult.OK;
            };
            cancelButton.Click += (_, _) => DialogResult = DialogResult.Cancel;
            CancelButton = cancelButton;
            Label L(string x) => new() { Text = x, AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, S(8), 0, S(2)) };
            var s = Column();
            s.Controls.AddRange(new Control[]
            {
                L("Name (Ordner, auch im Chat nutzbar)"), name, L("Titel"), title, L("Wofür"), usage, overrides,
                Dimmed("Das neue Rezept liegt in ComfyUI-MCP\\recipes und gehört zum selben Bereich. Es ist zunächst nicht Standard."),
                error,
            });
            var k = TextLine(ok, cancelButton);
            k.Margin = new Padding(0, S(12), 0, 0);
            s.Controls.Add(k);
            Controls.Add(s);
        }
    }

    private void DrawRecipeFile(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || rFiles.Items[e.Index] is not CatalogFile d) return;
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        Skin.FillItem(g, r, this, (e.State & DrawItemState.Selected) != 0, ThemeColors.Surface);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(g, d.Exists ? "✓" : "✗", Font, new Rectangle(r.X + S(8), r.Y + S(5), S(20), S(22)), d.Exists ? ThemeColors.Green : ThemeColors.Red, tf);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        string size = d.Size > 0 ? Gb(d.Size) : "";
        int gb = TextRenderer.MeasureText(size, small).Width + S(8);
        TextRenderer.DrawText(g, d.Name, Font, new Rectangle(r.X + S(30), r.Y + S(5), r.Width - S(30) - gb - S(6), S(22)), ThemeColors.Text, tf);
        string sub = d.Folder + (d.Recipes.Count > 1 ? $"  ·  auch in {d.Recipes.Count - 1} weiteren Rezepten" : "") + (d.Exists ? "" : d.Url != null ? "  ·  fehlt, Quelle bekannt" : "  ·  fehlt, keine Quelle");
        TextRenderer.DrawText(g, sub, small, new Rectangle(r.X + S(30), r.Y + S(25), r.Width - S(36), S(18)), d.Exists ? ThemeColors.Dimmed : ThemeColors.Red, tf);
        TextRenderer.DrawText(g, size, small, new Rectangle(r.Right - gb - S(4), r.Y + S(7), gb, S(20)), d.Exists ? ThemeColors.Dimmed : ThemeColors.Red, tf | TextFormatFlags.Right);
    }

    // ---------------------------------------------------------------- Datei

    private void ShowFile(CatalogFile d)
    {
        title.Text = d.Name;
        subtitle.Text = $"models\\{d.Folder}\\{d.FileName.Replace('/', '\\')}" + (d.Size > 0 ? $"  ·  {Gb(d.Size)}" : "");
        chips.Controls.Clear();
        chips.Controls.Add(d.Exists ? Chip("vorhanden ✓", ThemeColors.Green) : Chip("fehlt", ThemeColors.Red));
        if (d.Internal) chips.Controls.Add(Chip("ComfyUI intern", ThemeColors.Dimmed, "Gehört zu ComfyUI selbst (z. B. Vorschau-Decoder) – nicht löschen"));
        if (d.Purpose != null) chips.Controls.Add(Chip("Bild-MCP", ThemeColors.Dimmed, d.Purpose + " – nicht löschen"));
        else if (!d.Used) chips.Controls.Add(Chip("von keinem Rezept genutzt", ThemeColors.Yellow, "Kann gelöscht werden, wenn du es nicht selbst in ComfyUI brauchst"));
        if (d.Recipes.Count > 0) chips.Controls.Add(Chip($"{d.Recipes.Count} Rezept{(d.Recipes.Count == 1 ? "" : "e")}", ThemeColors.Text));
        if (d.Characters.Count > 0) chips.Controls.Add(Chip("Figur-LoRA", ThemeColors.Blue));
        if (d.Extras.Count > 0) chips.Controls.Add(Chip("Extra-LoRA", ThemeColors.Blue));
        if (d.License != null) chips.Controls.Add(Chip("Lizenz " + d.License, ThemeColors.Dimmed));

        dUsers.Items.Clear();
        foreach (string n in d.Recipes) if (data.Recipes.FirstOrDefault(r => r.Name == n) is CatalogRecipe r) dUsers.Items.Add(r);
        foreach (string n in d.Characters) if (data.Characters.FirstOrDefault(f => f.Name == n) is CatalogCharacter f) dUsers.Items.Add(f);
        foreach (string n in d.Extras) if (data.Extras.FirstOrDefault(x => x.Name == n) is CatalogExtra x) dUsers.Items.Add(x);
        if (dUsers.Items.Count == 0) dUsers.Items.Add(d.Internal ? "ComfyUI selbst" : "– niemand –");

        var q = new List<string>();
        if (d.Url != null) q.Add("Download: " + d.Url);
        if (d.Sha256 != null) q.Add("SHA256: " + d.Sha256);
        if (d.License != null) q.Add("Lizenz: " + d.License + " (Details auf der Seite)");
        if (q.Count == 0) q.Add("Keine Quelle in models.json bekannt – die Datei wurde von Hand oder über eine Adresse geladen.");
        dSource.Text = string.Join("\n\n", q);
        string? page = d.Page == null ? null : CivitaiUrl(d.Page) ?? (d.Page.StartsWith("http") ? d.Page : null);
        dPage.Visible = page != null;
        dPage.Text = "Seite öffnen: " + page;
        dPage.Tag = page;

        dLoad.Visible = !d.Exists;
        dLoad.Enabled = d.Url != null && running == null;
        dVerify.Visible = d.Exists && d.Sha256 != null;
        dVerify.Enabled = running == null;
        dExplorer.Enabled = d.Exists;
        dDelete.Visible = d.Exists && !d.Internal;
        Report(status, !d.Exists && d.Url == null ? "Keine Download-Quelle bekannt – Datei von Hand nach " + Path.Combine(data.ModelsFolder, d.Folder) + " legen." : "", ThemeColors.Dimmed);
    }

    private void DrawUsers(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        object o = dUsers.Items[e.Index];
        Skin.FillItem(e.Graphics, e.Bounds, this, (e.State & DrawItemState.Selected) != 0, ThemeColors.Surface);
        (string a, string b) = o switch
        {
            CatalogRecipe r => ("Rezept", $"{r.Title}  ({r.Name})"),
            CatalogCharacter f => ("Figur", f.Label),
            CatalogExtra x => ("Extra", $"{x.Label}  ({data.ExtraKinds.GetValueOrDefault(x.Kind) ?? x.Kind})"),
            _ => ("", o.ToString() ?? ""),
        };
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
        TextRenderer.DrawText(e.Graphics, a, Font, new Rectangle(e.Bounds.X + S(8), e.Bounds.Y, S(64), e.Bounds.Height), ThemeColors.Dimmed, tf);
        TextRenderer.DrawText(e.Graphics, b, Font, new Rectangle(e.Bounds.X + S(76), e.Bounds.Y, e.Bounds.Width - S(80), e.Bounds.Height), ThemeColors.Text, tf);
    }

    private async Task DeleteFileAsync()
    {
        if (current is not FileItem { D: var d } || !d.Exists || d.Internal) return;
        string text = $"{d.Name} ({Gb(d.Size)}) in den Papierkorb legen?";
        if (d.Recipes.Count > 0) text += $"\n\nAchtung: {d.Recipes.Count} Rezept(e) brauchen die Datei und funktionieren danach nicht mehr:\n" +
                                         string.Join("\n", d.Recipes.Take(8).Select(n => "  • " + n)) + (d.Recipes.Count > 8 ? "\n  • …" : "");
        if (d.Characters.Count > 0) text += "\n\nDie Figur(en) " + string.Join(", ", d.Characters) + " nutzen sie als LoRA.";
        if (MessageBox.Show(this, text, Text, MessageBoxButtons.OKCancel, d.Used ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.OK) return;
        try
        {
            ToRecycleBin(d.FullPath);
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); }
    }

    // ---------------------------------------------------------------- Figur

    private void ShowCharacter(CatalogCharacter f)
    {
        title.Text = Label(f.Label, f.Name);
        subtitle.Text = $"{f.Name}  ·  characters\\{Path.GetFileName(f.Folder)}\\character.json";
        Report(status, "", ThemeColors.Dimmed);
        JsonObject j;
        try { j = ImageCatalog.ReadCharacter(f); }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); return; }
        fLabel.Text = j["display_name"]?.ToString() ?? "";
        fAliases.Text = j["aliases"] is JsonArray a ? string.Join(", ", a.Select(x => x?.ToString())) : "";
        fAdult.Checked = j["adult"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
        fGender.SelectedIndex = Math.Max(0, Array.FindIndex(ImageCatalog.Genders, g => g.Key == j["gender"]?.ToString()));
        fDescription.Text = j["description"]?.ToString() ?? "";
        fOutfits.Text = j["outfits"] is JsonObject o ? string.Join("\r\n", o.Select(x => $"{x.Key}: {x.Value}")) : "";

        BuildLoras(fLoras, f.Loras, Label(f.Label, f.Name), loraFields, "Keine LoRA – die Figur wird nur über die Beschreibung gemalt (begrenzte Ähnlichkeit).");

        ShowCharacterImage(f);
    }

    /// <summary>Bild der Figur wie im Chat: reference.png, sonst Vorschau von Civitai (notfalls vom Bild-MCP geholt).
    /// Freizügige Vorschauen (nsfwLevel ≥ 4) erscheinen unscharf; ein Klick zeigt sie.</summary>
    private async void ShowCharacterImage(CatalogCharacter f)
    {
        imageLoad?.Cancel();
        var cts = imageLoad = new CancellationTokenSource();
        SetCharacterImage(null, null);
        fNoImage.Text = "Bild wird geladen …";
        (byte[] Data, int NsfwLevel)? pic;
        try { pic = await ImageCatalog.CharacterImageAsync(f, imageMcp, cts.Token); }
        catch (OperationCanceledException) { return; }
        if (cts.IsCancellationRequested || IsDisposed) return;

        Image? image = null;
        if (pic is { } p)
            try
            {
                using var ms = new MemoryStream(p.Data);
                using Image loaded = Image.FromStream(ms);
                image = new Bitmap(loaded);   // vom Stream lösen
            }
            catch { }
        if (image == null)
        {
            SetCharacterImage(null, null);
            fNoImage.Text = imageMcp.Ready
                ? "Kein Referenzbild (reference.png) und keine Vorschau von Civitai (kein Link oder Civitai nicht erreichbar)."
                : "Kein Referenzbild (reference.png). Die Vorschau von Civitai holt der Bild-MCP, sobald er läuft.";
            return;
        }
        if (pic!.Value.NsfwLevel >= 4) SetCharacterImage(Blurred(image), image);
        else SetCharacterImage(image, null);
    }

    /// <summary>Bild zeigen (null = keins); veiled = Original hinter einem unscharfen Bild, bis es angeklickt wird.</summary>
    private void SetCharacterImage(Image? shown, Image? veiled)
    {
        fImage.Image?.Dispose();
        veiledImage?.Dispose();
        fImage.Image = shown;
        veiledImage = veiled;
        fImage.Visible = shown != null;
        fImage.Cursor = veiled != null ? Cursors.Hand : Cursors.Default;
        fNoImage.Cursor = fImage.Cursor;
        fNoImage.Visible = shown == null || veiled != null;
        if (veiled != null)
        {
            fNoImage.Text = "Freizügige Vorschau – zum Anzeigen anklicken.";
            fNoImage.BringToFront();
        }
    }

    private void RevealCharacterImage()
    {
        if (veiledImage == null) return;
        Image original = veiledImage;
        veiledImage = null;
        SetCharacterImage(original, null);
    }

    /// <summary>Stark verkleinert und wieder vergrößert: wirkt wie ein Weichzeichner.</summary>
    private static Bitmap Blurred(Image source)
    {
        using var small = new Bitmap(Math.Max(1, source.Width / 32), Math.Max(1, source.Height / 32));
        using (Graphics g = Graphics.FromImage(small))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            g.DrawImage(source, 0, 0, small.Width, small.Height);
        }
        var result = new Bitmap(source.Width, source.Height);
        using (Graphics g = Graphics.FromImage(result))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(small, 0, 0, result.Width, result.Height);
        }
        return result;
    }

    private async Task SaveCharacterAsync()
    {
        if (current is not CharacterItem { F: var f }) return;
        if (fLabel.Text.Trim().Length == 0) { Report(status, "Bitte einen Anzeigenamen angeben.", ThemeColors.Red); return; }
        try
        {
            JsonObject j = ImageCatalog.ReadCharacter(f);
            j["display_name"] = fLabel.Text.Trim();
            j["aliases"] = new JsonArray(fAliases.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => (JsonNode)x).ToArray());
            j["adult"] = fAdult.Checked;
            j["gender"] = ImageCatalog.Genders[Math.Max(0, fGender.SelectedIndex)].Key;
            j["description"] = fDescription.Text.Trim();
            var outfits = new JsonObject();
            foreach (string textLine in fOutfits.Lines)
            {
                int i = textLine.IndexOf(':');
                if (i <= 0) continue;
                outfits[textLine[..i].Trim().ToLowerInvariant()] = textLine[(i + 1)..].Trim();
            }
            j["outfits"] = outfits;
            ApplyLoras(j, loraFields);
            ImageCatalog.WriteCharacter(f, j);
            changed = false;
            restartImageMcp();
            await ReloadAsync(f.Name);
            Report(status, "Gespeichert (vorherige Fassung: character.json.bak) – der Bild-MCP ist neu gestartet.", ThemeColors.Green);
        }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); }
    }

    /// <summary>
    /// Je LoRA ein Block mit festen Plätzen: oben Familie, Datei (✓/✗) und Stärke, darunter Auslöser und Quelle mit Link
    /// „Seite öffnen“ bzw. „Auf Civitai suchen“. Drei Blöcke passen ohne Bildlaufleiste in die Karte.
    /// </summary>
    private void BuildLoras(Panel target, List<CatalogLora> loras, string searchName, List<(CatalogLora, NumberBox, TextBox, TextBox)> fields, string empty)
    {
        foreach (Control c in target.Controls.Cast<Control>().ToList()) c.Dispose();
        target.Controls.Clear();
        fields.Clear();
        if (loras.Count == 0)
        {
            At(target, new Label { Text = empty, AutoSize = true, ForeColor = ThemeColors.Dimmed }, 0, 4);
            return;
        }
        const int blockH = 76, w = GW - 28 - 20;
        int y = 0;
        foreach (CatalogLora l in loras)
        {
            var b = At(target, new Panel(), 0, y, w, blockH - 8);
            y += blockH;
            var header = At(b, new Label
            {
                Text = $"{l.Family}   {(l.Exists ? "✓" : "✗ fehlt:")} {l.FileName}", AutoSize = false, AutoEllipsis = true, UseMnemonic = false,
                ForeColor = l.Exists ? ThemeColors.Text : ThemeColors.Red, Font = new Font(Font, FontStyle.Bold),
            }, 0, 4, w - 170, 22);
            tips.SetToolTip(header, header.Text);
            Caption(b, "Stärke", w - 140, -3);
            var st = At(b, Number(0, 3), w - 76, 0, 76, 0);
            st.DecimalPlaces = 2;
            st.Increment = 0.05m;
            st.Value = (decimal)Math.Clamp(l.Strength, 0, 3);
            Caption(b, "Auslöser", 0, 32);
            var tr = At(b, Input("Auslösewörter", 0), 70, 32, 380, 32);
            tr.Text = l.Trigger;
            Caption(b, "Quelle", 466, 32);
            var qu = At(b, Input("Link zur Download-Seite, z. B. https://civitai.com/models/…", 0), 520, 32, w - 520 - 140, 32);
            qu.Text = l.Source;
            var link = At(b, Link(""), w - 128, 39);
            void SetLink()
            {
                string? url = CivitaiUrl(qu.Text);
                link.Text = url != null ? "Seite öffnen" : "Auf Civitai suchen";
                link.Tag = url ?? "https://civitai.com/search/models?sortBy=models_v9&query=" + Uri.EscapeDataString(searchName.Split('(')[0].Trim());
            }
            SetLink();
            link.LinkClicked += (_, _) => { if (link.Tag is string u) Open(u); };
            st.ValueChanged += (_, _) => MarkChanged();
            tr.TextChanged += (_, _) => MarkChanged();
            qu.TextChanged += (_, _) => { SetLink(); MarkChanged(); };
            fields.Add((l, st, tr, qu));
        }
    }

    private static void ApplyLoras(JsonObject j, List<(CatalogLora L, NumberBox Strength, TextBox Trigger, TextBox Source)> fields)
    {
        if (j["loras"] is not JsonObject loras) return;
        foreach (var (l, st, tr, qu) in fields)
            if (loras[l.Family] is JsonObject lo)
            {
                lo["strength"] = Math.Round((double)st.Value, 2);
                lo["trigger"] = tr.Text.Trim();
                if (qu.Text.Trim().Length > 0) lo["_source"] = qu.Text.Trim(); else lo.Remove("_source");
            }
    }

    // ---------------------------------------------------------------- Extra

    private void ShowExtra(CatalogExtra x)
    {
        title.Text = Label(x.Label, x.Name);
        subtitle.Text = $"{x.Name}  ·  extras\\{Path.GetFileName(x.Folder)}\\extra.json";
        xChat.Text = $"Parameter extras, z. B. „extras: {x.Name}“ – mehrere mit Komma.\n\n" +
                     $"Bei Figuren auch als Outfit: „maid: extra:{x.Name}, white thighhighs“.\n\n" +
                     "Die Auslösewörter setzt der Bild-MCP selbst. Die Beschreibung sieht die KI bei der Auswahl – je klarer sie ist, " +
                     "desto eher nimmt die KI das Extra nur dann, wenn es passt.";
        Report(status, "", ThemeColors.Dimmed);
        JsonObject j;
        try { j = ImageCatalog.ReadJson(x.FileName); }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); return; }
        xLabel.Text = j["display_name"]?.ToString() ?? "";
        xDescription.Text = j["description"]?.ToString() ?? "";
        xTags.Text = j["tags"]?.ToString() ?? "";
        xKind.Items.Clear();
        foreach (var (k, v) in data.ExtraKinds) xKind.Items.Add(new KindEntry(k, v));
        xKind.SelectedItem = xKind.Items.OfType<KindEntry>().FirstOrDefault(a => a.Key == x.Kind) ?? xKind.Items.OfType<KindEntry>().LastOrDefault();
        BuildLoras(xLoras, x.Loras, Label(x.Label, x.Name), extraFields, "Keine LoRA – es werden nur die Ersatz-Tags genommen.");
    }

    private sealed record KindEntry(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private async Task SaveExtraAsync()
    {
        if (current is not ExtraItem { X: var x }) return;
        try
        {
            JsonObject j = ImageCatalog.ReadJson(x.FileName);
            j["display_name"] = xLabel.Text.Trim().Length > 0 ? xLabel.Text.Trim() : x.Name;
            j["description"] = xDescription.Text.Trim();
            if (xTags.Text.Trim().Length > 0) j["tags"] = xTags.Text.Trim(); else j.Remove("tags");
            if (xKind.SelectedItem is KindEntry a) j["kind"] = a.Key;
            ApplyLoras(j, extraFields);
            ImageCatalog.WriteJson(x.FileName, j);
            changed = false;
            restartImageMcp();
            await ReloadAsync("x:" + x.Name);
            Report(status, "Gespeichert – der Bild-MCP ist neu gestartet.", ThemeColors.Green);
        }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); }
    }

    private async Task RemoveExtraAsync()
    {
        if (current is not ExtraItem { X: var x }) return;
        var own = x.Loras.Where(l => l.Exists && data.Files.GetValueOrDefault(l.Key) is CatalogFile d && d.Extras.All(n => n == x.Name) && d.Characters.Count == 0 && d.Recipes.Count == 0)
                            .Select(l => data.Files[l.Key]).ToList();
        var users = data.Recipes.Where(r => r.OwnStyles.Count > 0).Select(r => r.Name).ToList();
        DialogResult a = MessageBox.Show(this,
            $"Extra „{x.Label}“ entfernen (Ordner in den Papierkorb)?" +
            (own.Count > 0 ? "\n\nAuch die LoRA-Datei(en) in den Papierkorb legen?\n" + string.Join("\n", own.Select(d => $"  • {d.Name} ({Gb(d.Size)})")) +
                                "\n\nJa = Extra und LoRA   ·   Nein = nur das Extra" : "") +
            (users.Count > 0 ? "\n\nHinweis: Wird es in einem Rezept als Stil genutzt, dort den Stil entfernen." : ""),
            Text, own.Count > 0 ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (a is DialogResult.Cancel) return;
        try
        {
            ToRecycleBin(x.Folder);
            if (a == DialogResult.Yes) foreach (CatalogFile d in own) ToRecycleBin(d.FullPath);
            changed = false;
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); }
    }

    // ---------------------------------------------------------------- Civitai

    private async Task CivitaiAsync(string kind)
    {
        List<string> fam = data.Families.Where(Civitai.Base.ContainsKey).ToList();
        if (fam.Count == 0) { MessageBox.Show(this, "Keine Rezept-Familie mit vollständigen Modellen gefunden – erst Bildmodelle laden.", Text); return; }
        string? created;
        using (var d = new CivitaiDialog(Icon!, fam, data.ModelsFolder, kind))
        {
            d.ShowDialog(this);
            created = d.CreatedPath;
        }
        if (created == null) return;
        restartImageMcp();
        bool character = created.EndsWith("character.json", StringComparison.OrdinalIgnoreCase);
        string name = Path.GetFileName(Path.GetDirectoryName(created)!);
        SwitchView(character ? View.Characters : View.Extras, false);
        await ReloadAsync(character ? name : "x:" + name);
    }

    private async Task RemoveCharacterAsync()
    {
        if (current is not CharacterItem { F: var f }) return;
        // LoRA-Dateien, die keine andere Figur nutzt
        var own = f.Loras.Where(l => l.Exists && data.Files.GetValueOrDefault(l.Key) is CatalogFile d && d.Characters.All(x => x == f.Name) && d.Recipes.Count == 0)
                            .Select(l => data.Files[l.Key]).ToList();
        DialogResult a = MessageBox.Show(this,
            $"Figur „{f.Label}“ entfernen (Ordner {f.Folder} in den Papierkorb)?" +
            (own.Count > 0 ? "\n\nAuch die LoRA-Datei(en) in den Papierkorb legen?\n" + string.Join("\n", own.Select(d => $"  • {d.Name} ({Gb(d.Size)})")) +
                                "\n\nJa = Figur und LoRA   ·   Nein = nur die Figur" : ""),
            Text, own.Count > 0 ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (a is DialogResult.Cancel) return;
        try
        {
            ToRecycleBin(f.Folder);
            if (a == DialogResult.Yes) foreach (CatalogFile d in own) ToRecycleBin(d.FullPath);
            changed = false;
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { Report(status, ex.Message, ThemeColors.Red); }
    }

    // ================================================================== Knöpfe links

    private async Task LinksAAsync()
    {
        switch (view)
        {
            case View.Recipes:
                LoadMissing(data.Missing);
                break;
            case View.Models:
                using (var d = new UrlDialog(Icon!, FolderList()))
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    string url = d.Address, folder = d.Folder;
                    string? name = d.TargetFileName;
                    Enqueue(new WorkItem($"lade {name ?? Path.GetFileName(new Uri(ImageCatalog.DownloadUrl(url)).AbsolutePath)} nach {folder}",
                        (p, ct) => ImageCatalog.DownloadUrlAsync(url, data.ModelsFolder, folder, name, p, ct)));
                }
                break;
            case View.Characters:
                await CivitaiAsync("character");
                break;
            default:
                await CivitaiAsync("");
                break;
        }
    }

    private async Task LinksBAsync()
    {
        switch (view)
        {
            case View.Recipes:
                InExplorer(Path.Combine(Paths.Mcp, "recipes"));
                break;
            case View.Models:
                using (var dlg = new OpenFileDialog
                {
                    Title = "Modelldatei(en) wählen", Multiselect = true,
                    Filter = "Modelle (*.safetensors;*.ckpt;*.pt;*.pth;*.gguf;*.bin)|*.safetensors;*.ckpt;*.pt;*.pth;*.gguf;*.bin|Alle Dateien (*.*)|*.*",
                    InitialDirectory = Directory.Exists(Paths.Downloads) ? Paths.Downloads : Paths.Root,
                })
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    using var od = new UrlDialog(Icon!, FolderList(), folderOnly: true);
                    if (od.ShowDialog(this) != DialogResult.OK) return;
                    string target = Path.Combine(data.ModelsFolder, od.Folder);
                    foreach (string source in dlg.FileNames)
                    {
                        string q = source;
                        Enqueue(new WorkItem($"verschiebe {Path.GetFileName(q)} nach {od.Folder}", (_, _) => Task.Run(() =>
                        {
                            Directory.CreateDirectory(target);
                            File.Move(q, Path.Combine(target, Path.GetFileName(q)), false);
                        })));
                    }
                }
                break;
            case View.Characters:
                await SetupLoraAsync();
                break;
            default:
                Directory.CreateDirectory(ImageCatalog.ExtraFolder);
                InExplorer(ImageCatalog.ExtraFolder);
                break;
        }
    }

    private List<string> FolderList()
    {
        var l = Directory.Exists(data.ModelsFolder)
            ? Directory.GetDirectories(data.ModelsFolder).Select(Path.GetFileName).OfType<string>().ToList()
            : new List<string>();
        foreach (string s in new[] { "checkpoints", "diffusion_models", "loras", "text_encoders", "vae", "upscale_models", "controlnet" })
            if (!l.Contains(s)) l.Add(s);
        return l.Where(x => x is not "configs" and not "vae_approx").OrderBy(x => x).ToList();
    }

    /// <summary>Neue Charakter-LoRA: setup-character.bat im Konsolenfenster (fragt Name und Auslöser), danach neu einlesen.</summary>
    private async Task SetupLoraAsync()
    {
        string bat = Path.Combine(Paths.Mcp, "setup-character.bat");
        if (!File.Exists(bat)) { Report(status, "setup-character.bat fehlt.", ThemeColors.Red); return; }
        using var dialog = new OpenFileDialog
        {
            Title = "Charakter-LoRA auswählen", Filter = "LoRA (*.safetensors)|*.safetensors", Multiselect = true,
            InitialDirectory = Directory.Exists(Paths.Downloads) ? Paths.Downloads : Paths.Root,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string files = string.Join(" ", dialog.FileNames.Select(f => $"\"{f}\""));
        try
        {
            using Process? p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{bat}\" {files}\"")
            { UseShellExecute = true, WorkingDirectory = Paths.Mcp });
            headerInfo.Text = "Figur wird im Konsolenfenster eingerichtet …";
            if (p != null) await p.WaitForExitAsync();
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { headerInfo.Text = ex.Message; }
    }

    // ================================================================== Warteschlange (Downloads, Prüfen, Verschieben)

    private void LoadMissing(IEnumerable<CatalogFile> files)
    {
        var list = files.Where(d => !d.Exists).DistinctBy(d => d.Key).ToList();
        var without = list.Where(d => d.Url == null).ToList();
        list = list.Where(d => d.Url != null).ToList();
        if (list.Count == 0)
        {
            if (without.Count > 0) MessageBox.Show(this, "Für diese Dateien ist keine Download-Quelle bekannt:\n" + string.Join("\n", without.Select(d => "  • " + d.Name)), Text);
            return;
        }
        long sum = list.Sum(d => d.Size);
        if (list.Count > 1 && MessageBox.Show(this, $"{list.Count} Dateien laden ({Gb(sum)})?\n\n" + string.Join("\n", list.Take(12).Select(d => $"  • {d.Name} ({Gb(d.Size)})")) +
                                               (list.Count > 12 ? "\n  • …" : "") + "\n\nDie Modelle stehen unter den Lizenzen ihrer Anbieter (Seite je Datei im Reiter „Modelle“).",
                                               Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        foreach (CatalogFile d in list)
        {
            CatalogFile x = d;
            var bd = new ImageFile(x.FileName, x.Folder, x.Url, x.Size, x.Sha256, x.Page, x.License, false);
            Enqueue(new WorkItem($"lade {x.Name}", (p, ct) => ImageModels.LoadAsync(bd, data.ModelsFolder, p, ct)));
        }
    }

    private void Check(CatalogFile d)
    {
        Enqueue(new WorkItem($"prüfe {d.Name}", async (p, ct) =>
        {
            string actual = await ImageCatalog.Sha256Async(d.FullPath, p, ct);
            bool ok = string.Equals(actual, d.Sha256, StringComparison.OrdinalIgnoreCase);
            BeginInvoke(() => Report(status, ok ? "Prüfsumme stimmt – die Datei ist unbeschädigt."
                                                  : $"Prüfsumme stimmt NICHT (ist {actual[..16]}…) – Datei beschädigt oder eine andere Version. Löschen und neu laden.",
                                     ok ? ThemeColors.Green : ThemeColors.Red));
        }, IsNew: false));
    }

    private void Enqueue(WorkItem a)
    {
        queue.Enqueue(a);
        if (running == null) _ = ProcessQueueAsync();
    }

    private async Task ProcessQueueAsync()
    {
        running = new CancellationTokenSource();
        loadStrip.Visible = true;
        bool reload = false;
        var error = new List<string>();
        int nr = 0;
        try
        {
            while (queue.Count > 0 && !running.IsCancellationRequested)
            {
                WorkItem a = queue.Dequeue();
                nr++;
                int rest = queue.Count;
                string header = a.Text + (rest > 0 ? $"   (noch {rest} danach)" : "");
                loadText.Text = header;
                loadBar.Value = 0;
                var clock = Stopwatch.StartNew();
                var progress = new Progress<(long Read, long Total)>(x =>
                {
                    double mbs = x.Read / 1e6 / Math.Max(0.5, clock.Elapsed.TotalSeconds);
                    if (x.Total > 0) loadBar.Value = (int)Math.Clamp(1000 * x.Read / x.Total, 0, 1000);
                    string time = x.Total > 0 && mbs > 0 ? $", noch {TimeSpan.FromSeconds((x.Total - x.Read) / 1e6 / mbs):h\\:mm\\:ss}" : "";
                    loadText.Text = $"{header}  –  {x.Read / 1e9:0.00} / {x.Total / 1e9:0.00} GB ({mbs:0} MB/s{time})";
                });
                try
                {
                    await a.Work(progress, running.Token);
                    reload |= a.IsNew;
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { error.Add(ex.Message); }
            }
        }
        finally
        {
            bool cancelled = running.IsCancellationRequested;
            running.Dispose();
            running = null;
            queue.Clear();
            if (!IsDisposed)
            {
                loadStrip.Visible = false;
                if (reload) { restartImageMcp(); await ReloadAsync(); }
                else if (current != null) Display(current);
                if (cancelled) headerInfo.Text = "Abgebrochen. Halb geladene Dateien (.part) liegen noch im models-Ordner.";
                if (error.Count > 0) MessageBox.Show(this, string.Join("\n\n", error), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (running != null && e.CloseReason == CloseReason.UserClosing)
        {
            if (MessageBox.Show(this, "Es läuft noch ein Download. Abbrechen und schließen?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            { e.Cancel = true; return; }
            queue.Clear();
            running.Cancel();
        }
        else if (changed && e.CloseReason == CloseReason.UserClosing && !DiscardOk()) { e.Cancel = true; return; }
        imageLoad?.Cancel();
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.S) && changed)
        {
            if (current is RecipeItem) _ = SaveRecipeAsync();
            else if (current is CharacterItem) _ = SaveCharacterAsync();
            else if (current is ExtraItem) _ = SaveExtraAsync();
            return true;
        }
        if (keyData == (Keys.Control | Keys.F)) { filter.Focus(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ================================================================== Dialog: Adresse / Zielordner

    /// <summary>Kleiner Dialog: Download-Adresse, Zielordner unter models, optional Dateiname (oder nur den Ordner).</summary>
    private sealed class UrlDialog : WindowBase
    {
        private readonly TextBox address, name;
        private readonly ComboBox folder;
        public string Address => address.Text.Trim();
        public string Folder => folder.Text.Trim();
        public string? TargetFileName => name.Text.Trim().Length > 0 ? name.Text.Trim() : null;

        public UrlDialog(Icon icon, List<string> folderList, bool folderOnly = false)
            : base(folderOnly ? "Zielordner wählen" : "Modell von einer Adresse laden", icon)
        {
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(S(18));
            address = Input("https://huggingface.co/…/resolve/main/datei.safetensors oder civitai.com/models/…?modelVersionId=…", S(560));
            name = Input("leer = Name aus der Adresse", S(300));
            folder = new ThemedComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = S(240), BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text, FlatStyle = FlatStyle.Flat };
            folder.Items.AddRange(folderList.ToArray());
            folder.Text = folderList.Contains("loras") ? "loras" : folderList.FirstOrDefault() ?? "";
            var ok = MakeButton(folderOnly ? "Übernehmen" : "Laden", ThemeColors.AccentDark);
            var cancelButton = MakeButton("Abbrechen", ThemeColors.Surface);
            ok.Click += (_, _) =>
            {
                if (!folderOnly && !Uri.TryCreate(Address, UriKind.Absolute, out _)) { address.Focus(); return; }
                if (Folder.Length == 0 || Folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { folder.Focus(); return; }
                DialogResult = DialogResult.OK;
            };
            cancelButton.Click += (_, _) => DialogResult = DialogResult.Cancel;
            AcceptButton = ok;
            CancelButton = cancelButton;
            var s = Column();
            if (!folderOnly)
            {
                s.Controls.Add(Dimmed("Adresse der Datei (Hugging Face, Civitai oder direkt). Civitai/HF mit Anmeldung: CIVITAI_TOKEN bzw. HF_TOKEN setzen."));
                s.Controls.Add(address);
            }
            s.Controls.Add(TextLine(new Label { Text = "Zielordner", AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, S(4), S(8), 0) }, folder));
            if (!folderOnly)
                s.Controls.Add(TextLine(new Label { Text = "Dateiname", AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, S(4), S(8), 0) }, name));
            s.Controls.Add(Dimmed("checkpoints = komplette SDXL/SD-Modelle · diffusion_models = Flux/Qwen/… · loras · text_encoders · vae · upscale_models"));
            var k = TextLine(ok, cancelButton);
            k.Margin = new Padding(0, S(14), 0, 0);
            s.Controls.Add(k);
            Controls.Add(s);
        }
    }
}
