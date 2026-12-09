using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// Fenster „ComfyUI“: Rezepte, Modelle, Figuren und Extras des Bild-MCP verwalten – vier Reiter links, rechts die Detailseite
/// im festen Raster (ImagesWindow.Layout.cs):
///   Rezepte  – Modelldateien, Grafikspeicher (passt es in den VRAM?), ein-/ausschalten, Standard, Sampler, Stile, Prompt-Hinweis
///   Modelle  – alle Dateien unter ComfyUI/models: wer sie nutzt, Quelle/Lizenz, laden, prüfen, löschen; neue per Adresse/Datei
///   Figuren  – Charakter-LoRAs: Namen, Auslösewörter, Stärke, Outfits; neue LoRA einrichten
///   Extras   – Stil-, Kleidungs-, Pose-LoRAs …
/// Eigene Rezept-Anpassungen stehen in ComfyUI-MCP/recipes.local.json; nach Änderungen startet der Bild-MCP neu.
/// Nachbau des Windows-Fensters (Manager/Windows/ImagesWindow*.cs) mit Avalonia, gleiche Aufteilung und gleiches Raster.
/// </summary>
internal sealed partial class ImagesWindow : Window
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
    private readonly Action openKeys;
    private readonly ImageMcp imageMcp;
    private CancellationTokenSource? imageLoad;   // Bild der gerade gezeigten Figur
    private bool imageVeiled;                      // freizügige Vorschau unscharf, bis sie angeklickt wird
    private CatalogData data = new();
    private View view = View.Recipes;

    // links
    private readonly Button[] tabs = new Button[4];
    private readonly TextBox filter;
    private readonly ListBox list;
    private List<Item> entries = new();
    private readonly Button linksA, linksB;
    private readonly TextBlock headerInfo;
    private readonly Panel right;
    private readonly Canvas detail;

    private List<(string Name, string Extra)> ownStyles = new();
    private readonly List<(CatalogSampler S, string Field, Control C)> samplerFields = new();
    private readonly List<(CatalogLora L, NumericUpDown Strength, TextBox Trigger, TextBox Source)> loraFields = new();
    private readonly List<(CatalogLora L, NumericUpDown Strength, TextBox Trigger, TextBox Source)> extraFields = new();

    // Grafikkarte und Schätzung je Rezept (für Liste und Karte „Grafikspeicher“)
    private GpuInfo? gpu;
    private readonly Dictionary<string, RecipeEstimate> estimates = new();

    // Lade-Leiste (links unter der Liste, nur während eines Auftrags)
    private readonly DockPanel loadStrip;
    private readonly TextBlock loadText;
    private readonly ProgressBar loadBar;
    private readonly Button loadStop;
    private readonly Queue<WorkItem> queue = new();
    private CancellationTokenSource? running;

    private Item? current;
    private bool changed, filling, switching, closed, closeConfirmed;
    private int lastSelection = -1;

    /// <param name="restartImageMcp">Bild-MCP neu starten (nach jeder gespeicherten Änderung).</param>
    /// <param name="openKeys">Einstellungen beim Reiter „Zugangsschlüssel“ öffnen (Civitai-API-Key).</param>
    /// <param name="imageMcp">Bild-MCP: liefert das Bild einer Figur, wenn im Figur-Ordner keins liegt.</param>
    public ImagesWindow(Action restartImageMcp, Action openKeys, ImageMcp imageMcp)
    {
        this.restartImageMcp = restartImageMcp;
        this.imageMcp = imageMcp;
        this.openKeys = openKeys;
        Title = AppInfo.Versioned("Local AI Manager – ComfyUI");
        Icon = Ui.AppIcon();
        // Feste Größe wie das Fenster „Modelle“: jede Karte hat ihren festen Platz, nichts verschiebt sich
        Width = 1344;
        Height = 840;
        CanResize = false;
        FontSize = Draw.FontSize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // ---------------- links: Reiter, Suche, Liste, Übersicht, Lade-Leiste, zwei Knöpfe
        var tabBar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 6, Height = 38, Margin = new Thickness(0, 0, 0, 8) };
        string[] names = { "Rezepte", "Modelle", "Figuren", "Extras" };
        for (int i = 0; i < 4; i++)
        {
            Button b = MakeButton(names[i]);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.VerticalAlignment = VerticalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.Padding = new Thickness(0);
            var nr = (View)i;
            b.Click += async (_, _) => await SwitchViewAsync(nr);
            Grid.SetColumn(b, i);
            tabBar.Children.Add(b);
            tabs[i] = b;
        }
        filter = Input("Suchen … (Strg+F)");
        filter.Margin = new Thickness(0, 0, 0, 8);
        list = List();
        // Übersicht (Anzahl Rezepte, Modelle, Figuren) unter der Liste; zu lang → „…“, voller Text als Tooltip
        headerInfo = Label("", K.Dimmed, trim: true);
        headerInfo.Margin = new Thickness(0, 6, 0, 0);
        headerInfo.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Tip(headerInfo, headerInfo.Text); };
        var leftButtons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, Height = 46, Margin = new Thickness(0, 8, 0, 0) };
        linksA = MakeButton("", K.AccentDark);
        linksB = MakeButton("");
        foreach (Button b in new[] { linksA, linksB })
        {
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.VerticalAlignment = VerticalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
        }
        Grid.SetColumn(linksB, 1);
        leftButtons.Children.Add(linksA);
        leftButtons.Children.Add(linksB);

        // Lade-Leiste: Text, darunter Balken und „Abbrechen“ – schiebt nur die Liste etwas zusammen, rechts bleibt alles stehen
        loadText = Label("", K.Text, trim: true);
        loadText.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Tip(loadText, loadText.Text); };
        loadBar = new ProgressBar { Minimum = 0, Maximum = 1000, Height = 8, MinHeight = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        loadStop = MakeButton("Abbrechen");
        loadStop.Width = 100;
        loadStop.HorizontalContentAlignment = HorizontalAlignment.Center;
        var loadRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(loadStop, Dock.Right);
        loadRow.Children.Add(loadStop);
        loadRow.Children.Add(loadBar);
        loadStrip = new DockPanel { IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(loadText, Dock.Top);
        loadStrip.Children.Add(loadText);
        loadStrip.Children.Add(loadRow);

        // Reihenfolge: zuerst angedockt liegt außen – unten also Knöpfe, darüber Lade-Leiste, darüber die Übersicht
        var left = new DockPanel { Width = 360 - 18, Margin = new Thickness(12, 10, 6, 10) };
        DockPanel.SetDock(tabBar, Dock.Top);
        DockPanel.SetDock(filter, Dock.Top);
        DockPanel.SetDock(leftButtons, Dock.Bottom);
        DockPanel.SetDock(loadStrip, Dock.Bottom);
        DockPanel.SetDock(headerInfo, Dock.Bottom);
        left.Children.Add(tabBar);
        left.Children.Add(filter);
        left.Children.Add(leftButtons);
        left.Children.Add(loadStrip);
        left.Children.Add(headerInfo);
        left.Children.Add(list);

        // ---------------- rechts: Detailseite im festen Raster
        right = new Panel { Margin = new Thickness(0, 10, 12, 10) };
        detail = BuildDetail();
        right.Children.Add(detail);
        var root = new DockPanel();
        DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(left);
        root.Children.Add(right);
        Content = root;

        // ---------------- Ereignisse
        list.SelectionChanged += (_, _) => _ = SelectionChangedAsync();
        filter.OnText(() => { if (!switching) FillList(); });
        linksA.Click += async (_, _) => await LinksAAsync();
        linksB.Click += async (_, _) => await LinksBAsync();

        rFiles.DoubleTapped += async (_, _) => { if (Selected(rFiles) is CatalogFile d) await JumpAsync(View.Models, d.Key); };
        rLoadMissing.Click += async (_, _) => { if (current is RecipeItem rp) await LoadMissingAsync(data.FilesOf(rp.R).Where(d => !d.Exists)); };
        rOn.IsCheckedChanged += (_, _) => MarkChanged();
        rDefault.IsCheckedChanged += (_, _) => MarkChanged();
        rRecipeValues.Click += (_, _) => SamplerRecipeValues();
        rHint.OnText(() => { ShowHintInfo(); MarkChanged(); });
        rHintReset.Click += (_, _) => { if (current is RecipeItem { R: var r }) rHint.Text = r.PromptHintRecipe; };
        rSave.Click += async (_, _) => await SaveRecipeAsync();
        rDiscard.Click += (_, _) => { if (current != null) Display(current); };
        rFolder.Click += (_, _) => { if (current is RecipeItem rp) FileOps.ShowInFolder(rp.R.Folder); };

        dUsers.DoubleTapped += async (_, _) =>
        {
            if (Selected(dUsers) is CatalogRecipe r) await JumpAsync(View.Recipes, r.Name);
            else if (Selected(dUsers) is CatalogCharacter f) await JumpAsync(View.Characters, f.Name);
            else if (Selected(dUsers) is CatalogExtra x) await JumpAsync(View.Extras, "x:" + x.Name);
        };
        dPage.Click += (_, _) => { if (dPage.Tag is string u) Open(u); };
        dLoad.Click += async (_, _) => { if (current is FileItem dp) await LoadMissingAsync(new[] { dp.D }); };
        dVerify.Click += (_, _) => { if (current is FileItem dp) Check(dp.D); };
        dExplorer.Click += (_, _) => { if (current is FileItem dp) FileOps.ShowInFolder(dp.D.FullPath); };
        dDelete.Click += async (_, _) => await DeleteFileAsync();

        foreach (TextBox t in new[] { fLabel, fAliases, fDescription, fOutfits }) t.OnText(() => MarkChanged());
        fAdult.IsCheckedChanged += (_, _) => MarkChanged();
        fGender.SelectionChanged += (_, _) => MarkChanged();
        fSave.Click += async (_, _) => await SaveCharacterAsync();
        fDiscard.Click += (_, _) => { if (current != null) Display(current); };
        fFolder.Click += (_, _) => { if (current is CharacterItem fp) FileOps.ShowInFolder(fp.F.Folder); };
        fRemove.Click += async (_, _) => await RemoveCharacterAsync();

        foreach (TextBox t in new[] { xLabel, xDescription, xTags }) t.OnText(() => MarkChanged());
        xKind.SelectionChanged += (_, _) => MarkChanged();
        xSave.Click += async (_, _) => await SaveExtraAsync();
        xDiscard.Click += (_, _) => { if (current != null) Display(current); };
        xFolder.Click += (_, _) => { if (current is ExtraItem xp) FileOps.ShowInFolder(xp.X.Folder); };
        xRemove.Click += async (_, _) => await RemoveExtraAsync();

        rAddStyle.Click += (_, _) => AddStyle();
        rDefaultStyle.SelectionChanged += (_, _) => MarkChanged();
        rCopy.Click += async (_, _) => await CopyRecipeAsync();
        rRemove.Click += async (_, _) => await RemoveRecipeAsync();

        loadStop.Click += (_, _) => { queue.Clear(); running?.Cancel(); };
        KeyDown += (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            if (e.Key == Key.S && changed)
            {
                e.Handled = true;
                if (current is RecipeItem) _ = SaveRecipeAsync();
                else if (current is CharacterItem) _ = SaveCharacterAsync();
                else if (current is ExtraItem) _ = SaveExtraAsync();
            }
            else if (e.Key == Key.F)
            {
                e.Handled = true;
                filter.Focus();
            }
        };
        Opened += async (_, _) =>
        {
            ApplyView(view);
            ShowRecipeTab(0);
            gpu = await SystemInfo.GpuAsync();
            await ReloadAsync();
        };
    }

    /// <summary>Gleich beim Öffnen einen Reiter zeigen (z. B. „Models“).</summary>
    public void StartView(string name)
    {
        if (Enum.TryParse(name, out View a)) view = a;
    }

    // ================================================================== Aufbau-Helfer

    /// <summary>"civitai.com/models/123 (…), Stärke …" → "https://civitai.com/models/123"; null, wenn keine Adresse drinsteht.</summary>
    private static string? CivitaiUrl(string text)
    {
        var m = Regex.Match(text, @"(?:https?://)?(?:www\.)?(civitai\.(?:com|green)/[^\s,;)]+|huggingface\.co/[^\s,;)]+)");
        return m.Success ? "https://" + m.Groups[1].Value : null;
    }

    private static void Report(TextBlock l, string text, string color)
    {
        l.Text = text;
        l.Fg(color);
    }

    /// <summary>Schätzung des Grafikspeichers je Rezept (zwischengespeichert, bis neu eingelesen wird).</summary>
    private RecipeEstimate EstimateOf(CatalogRecipe r)
    {
        if (!estimates.TryGetValue(r.Name, out RecipeEstimate? e)) estimates[r.Name] = e = RecipeMemory.Estimate(data, r, gpu);
        return e;
    }

    // ---------------- Meldungen (Avalonia hat kein MessageBox: eigenes Fenster, modal zu diesem)

    private Task<int> Dialog(string text, HintKind kind, int defaultButton, params string[] buttons) =>
        MessageWindow.ShowAsync("Local AI Manager – ComfyUI", text, kind, buttons, defaultButton, owner: this);

    private async Task<bool> YesNo(string text, HintKind kind = HintKind.Info) => await Dialog(text, kind, 1, "Nein", "Ja") == 1;

    private async Task<bool> OkCancel(string text, HintKind kind = HintKind.Info) => await Dialog(text, kind, 1, "Abbrechen", "OK") == 1;

    /// <summary>Ja / Nein / Abbrechen: true = Ja, false = Nein, null = abgebrochen.</summary>
    private async Task<bool?> YesNoCancel(string text, HintKind kind = HintKind.Warning) =>
        await Dialog(text, kind, 2, "Abbrechen", "Nein", "Ja") switch { 2 => true, 1 => false, _ => null };

    // ================================================================== Laden & Liste

    private async Task ReloadAsync(string? selection = null)
    {
        selection ??= KeyOf(current);
        headerInfo.Text = "lese Rezepte und Modelle …";
        headerInfo.Fg(K.Dimmed);
        try { data = await ImageCatalog.ReadAsync(); }
        catch (Exception ex) { Report(headerInfo, ex.Message, K.Red); return; }
        if (closed) return;
        long sum = data.Files.Values.Where(d => d.Exists).Sum(d => d.Size);
        int missing = data.Missing.Count();
        headerInfo.Text = $"{data.Recipes.Count} Rezepte ({data.Recipes.Count(r => r.Disabled)} aus)  ·  {data.Files.Values.Count(d => d.Exists)} Modelle, {Gb(sum)}" +
                          (missing > 0 ? $"  ·  {missing} fehlen" : "") + $"  ·  {data.Characters.Count} Figuren";
        current = null;
        changed = false;
        estimates.Clear();
        FillList(selection);
    }

    private static string? KeyOf(Item? p) => p switch
    {
        RecipeItem r => r.R.Name, FileItem d => d.D.Key, CharacterItem f => f.F.Name, ExtraItem x => "x:" + x.X.Name, _ => null,
    };

    private async Task SwitchViewAsync(View a)
    {
        if (!await DiscardOkAsync()) return;
        ApplyView(a);
        FillList();
    }

    /// <summary>Reiter umschalten: Aussehen der Reiter, Knöpfe unten, Suche leeren (ohne die Liste zu füllen).</summary>
    private void ApplyView(View a)
    {
        view = a;
        for (int i = 0; i < 4; i++) tabs[i].Classes.Set("accent", i == (int)a);
        (string ta, string tb) = a switch
        {
            View.Recipes => ("Alle fehlenden laden", "Rezepte-Ordner"),
            View.Models => ("+ Von Adresse …", "+ Datei …"),
            View.Characters => ("+ Von Civitai …", "+ LoRA-Datei …"),
            _ => ("+ Von Civitai …", "Extras-Ordner"),
        };
        linksA.Content = ta;
        linksB.Content = tb;
        switching = true;
        filter.Text = "";
        switching = false;
        changed = false;
    }

    private void FillList(string? selection = null)
    {
        selection ??= KeyOf(current);
        string f = (filter.Text ?? "").Trim();
        bool Fits(params string?[] t) => f.Length == 0 || t.Any(x => x?.Contains(f, StringComparison.OrdinalIgnoreCase) == true);
        var found = new List<Item>();
        switch (view)
        {
            case View.Recipes:
                foreach (var g in data.Recipes.Where(r => Fits(r.Name, r.Title, r.Model, r.Area)).GroupBy(r => r.Area))
                {
                    found.Add(new Header { Text = $"{g.Key.ToUpperInvariant().Replace('_', ' ')}  ·  {g.Count()}" });
                    found.AddRange(g.OrderBy(r => r.Disabled).ThenByDescending(r => r.IsDefault).ThenBy(r => r.Name).Select(r => new RecipeItem { R = r }));
                }
                linksA.IsEnabled = data.Missing.Any(d => d.Url != null) && running == null;
                break;
            case View.Models:
                foreach (var g in data.Files.Values.Where(d => Fits(d.FileName, d.Folder)).GroupBy(d => d.Folder).OrderBy(g => g.Key))
                {
                    found.Add(new Header { Text = $"{g.Key.ToUpperInvariant()}  ·  {Gb(g.Where(d => d.Exists).Sum(d => d.Size))}" });
                    found.AddRange(g.OrderBy(d => d.Exists).ThenBy(d => d.FileName, StringComparer.OrdinalIgnoreCase).Select(d => new FileItem { D = d }));
                }
                linksA.IsEnabled = running == null;
                break;
            case View.Characters:
                // immer nach dem Anzeigenamen sortiert
                found.AddRange(data.Characters.Where(x => Fits(x.Name, x.Label)).OrderBy(x => LabelOf(x.Label, x.Name), StringComparer.CurrentCultureIgnoreCase)
                                              .Select(x => new CharacterItem { F = x }));
                linksA.IsEnabled = true;
                break;
            default:
                foreach (var g in data.Extras.Where(x => Fits(x.Name, x.Label, x.Kind)).GroupBy(x => x.Kind).OrderBy(g => g.Key))
                {
                    found.Add(new Header { Text = $"{(data.ExtraKinds.GetValueOrDefault(g.Key) ?? g.Key).ToUpperInvariant()}  ·  {g.Count()}" });
                    // je Art nach dem Anzeigenamen sortiert
                    found.AddRange(g.OrderBy(x => LabelOf(x.Label, x.Name), StringComparer.CurrentCultureIgnoreCase).Select(x => new ExtraItem { X = x }));
                }
                linksA.IsEnabled = true;
                break;
        }
        switching = true;
        entries = found;
        list.Items.Clear();
        ResetScroll(list);
        foreach (Item p in found)
        {
            Item item = p;
            list.Items.Add(Row(item, item is Header ? 34 : 50, (g, r) => DrawList(g, r, item), item is not Header));
        }
        int i = selection == null ? -1 : found.FindIndex(p => KeyOf(p) == selection);   // null passt sonst auf die erste Überschrift
        if (i < 0) i = found.FindIndex(p => p is not Header);
        lastSelection = -1;
        list.SelectedIndex = -1;
        switching = false;
        if (i >= 0)
        {
            list.SelectedIndex = i;   // löst Anzeigen aus
            list.ScrollIntoView(i);
        }
        else
        {
            current = null;
            foreach (Control c in new Control[] { recipePage, filePage, characterPage, extraPage }) c.IsVisible = false;
            foreach (TextBlock l in new[] { title, subtitle, usage, warning, status }) l.Text = "";
            ClearChips();
        }
    }

    /// <summary>Anzeigename, sonst der interne Name.</summary>
    private static string LabelOf(string label, string name) => label.Trim().Length > 0 ? label : name;

    private async Task JumpAsync(View a, string key)
    {
        if (!await DiscardOkAsync()) return;
        changed = false;
        ApplyView(a);
        FillList(key);
    }

    private async Task<bool> DiscardOkAsync() =>
        !changed || await YesNo("Die Änderungen sind noch nicht gespeichert. Verwerfen?");

    private async Task SelectionChangedAsync()
    {
        if (switching) return;
        int i = list.SelectedIndex;
        if (i < 0 || i >= entries.Count) return;
        if (entries[i] is Header)
        {
            SetSelection(lastSelection >= 0 && lastSelection < entries.Count ? lastSelection : -1);
            return;
        }
        if (changed && i != lastSelection)
        {
            SetSelection(lastSelection);   // erst zurück, nach „Ja“ wieder hin
            if (!await DiscardOkAsync()) return;
            changed = false;
            SetSelection(i);
        }
        lastSelection = i;
        Display(entries[i]);
    }

    /// <summary>Auswahl der Liste setzen, ohne Anzeigen auszulösen.</summary>
    private void SetSelection(int i)
    {
        switching = true;
        list.SelectedIndex = i;
        switching = false;
    }

    private void DrawList(DrawingContext g, Rect r, Item item)
    {
        switch (item)
        {
            case Header k:
                DrawHeader(g, r, k.Text);
                break;
            case RecipeItem { R: var rc }:
            {
                int missing = data.FilesOf(rc).Count(d => !d.Exists) + rc.MissingNodes.Count;
                bool adjusted = rc.Sampler.Any(s => s.Local.Count > 0) || rc.OwnPromptHint;
                string z2 = $"{rc.Name}" + (rc.IsDefault ? "  ·  ★ Standard" : "") + (adjusted ? "  ·  angepasst" : "") + (rc.Nsfw ? "  ·  NSFW" : "");
                // rechts: aus / fehlende Dateien / geschätzter Grafikspeicher (grün passt, gelb knapp, rot lagert aus)
                RecipeEstimate est = EstimateOf(rc);
                string rightText = rc.Disabled ? "aus" : missing > 0 ? $"fehlt {missing}" : $"{Gb(est.Peak.Total)} {est.Short}".Trim();
                string color = rc.Disabled ? K.Dimmed : missing > 0 ? K.Red : RecipeMemoryView.FitColor(est.Fit);
                DrawEntry(g, r, rc.Title.Length > 0 ? rc.Title : rc.Name, z2, rightText, color, missing > 0 && !rc.Disabled ? K.Red : null);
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
                string? entry = !d.Exists ? K.Red : !d.Used && !d.Internal ? K.Yellow : null;
                DrawEntry(g, r, d.Name, sub + usage2, d.Size > 0 ? Gb(d.Size) : "", d.Exists ? K.Dimmed : K.Red, entry);
                break;
            }
            case CharacterItem { F: var f }:
            {
                bool missing = f.Loras.Any(l => !l.Exists);
                string z2 = f.Loras.Count == 0 ? "keine LoRA – nur Beschreibung" : string.Join(", ", f.Loras.Select(l => l.Family)) + (missing ? "  ·  LoRA fehlt" : "");
                DrawEntry(g, r, LabelOf(f.Label, f.Name), z2, f.Name, K.Dimmed, missing ? K.Red : null);
                break;
            }
            case ExtraItem { X: var x }:
            {
                bool missing = x.Loras.Any(l => !l.Exists);
                string z2 = x.Loras.Count == 0 ? "keine LoRA" : string.Join(", ", x.Loras.Select(l => l.Family)) + (missing ? "  ·  LoRA fehlt" : "");
                DrawEntry(g, r, LabelOf(x.Label, x.Name), z2, x.Name, K.Dimmed, missing ? K.Red : null);
                break;
            }
        }
    }

    // ================================================================== Anzeigen

    private void Display(Item p)
    {
        current = p;
        filling = true;
        try
        {
            recipePage.IsVisible = p is RecipeItem;
            filePage.IsVisible = p is FileItem;
            characterPage.IsVisible = p is CharacterItem;
            extraPage.IsVisible = p is ExtraItem;
            ClearChips();
            usage.Text = warning.Text = "";
            switch (p)
            {
                case RecipeItem rp: ShowRecipe(rp.R); break;
                case FileItem dp: ShowFile(dp.D); break;
                case CharacterItem fp: ShowCharacter(fp.F); break;
                case ExtraItem xp: ShowExtra(xp.X); break;
            }
        }
        finally { filling = false; }
        changed = false;
        rSave.IsEnabled = rDiscard.IsEnabled = fSave.IsEnabled = fDiscard.IsEnabled = xSave.IsEnabled = xDiscard.IsEnabled = false;
    }

    private void MarkChanged()
    {
        if (filling) return;
        changed = true;
        rSave.IsEnabled = rDiscard.IsEnabled = fSave.IsEnabled = fDiscard.IsEnabled = xSave.IsEnabled = xDiscard.IsEnabled = true;
    }

    // ---------------------------------------------------------------- Rezept

    private void ShowRecipe(CatalogRecipe r)
    {
        title.Text = r.Title.Length > 0 ? r.Title : r.Name;
        subtitle.Text = $"{r.Name}  ·  Bereich {r.Area}";
        AddChip(Chip(r.Family, K.Text, "Modell-Familie"));
        AddChip(Chip("Stufe " + (r.Tier switch { "fast" => "schnell", "mobile" => "mobil", var t => t }), K.Text,
                     r.Tier switch { "high" => "2K bis 8K, dauert länger", "mobile" => "für Grafikkarten mit 6 GB (Notebook), nur auf Wunsch", _ => null }));
        AddChip(r.Status == "tested" ? Chip("getestet ✓", K.Green)
                : Chip(r.Status switch { "" or "untested" => "ungetestet", "planned" => "geplant", var s => s }, K.Dimmed));
        if (r.InputImage) AddChip(Chip("braucht Eingabebild", K.Blue));
        if (r.Nsfw) AddChip(Chip("NSFW", K.Red, "Nur über das Werkzeug bild_nsfw und nur mit erwachsenen Figuren"));
        if (r.IsDefault) AddChip(Chip("★ Standard", K.Yellow, "Wird genommen, wenn im Chat kein Rezept genannt ist"));
        if (r.Disabled) AddChip(Chip("ausgeschaltet", K.Dimmed));
        if (r.OwnPromptHint) AddChip(Chip("eigener Prompt-Hinweis", K.Accent, "Der Prompt-Hinweis kommt aus recipes.local.json statt aus recipe.json"));
        usage.Text = r.Usage;
        if (r.MissingNodes.Count > 0)
            warning.Text = "Es fehlen ComfyUI-Zusatzknoten: " + string.Join(", ", r.MissingNodes) +
                           " (Local AI Manager verknüpft eigene Knoten beim Start; andere über den ComfyUI-Manager installieren).";
        rHint.Text = r.PromptHint;
        ShowHintInfo();
        RecipeEstimate est = EstimateOf(r);
        rMemory.Set(est, gpu == null ? (SystemInfo.NvidiaMissing ? "keine NVIDIA-Karte" : "Grafikkarte unbekannt")
                                     : $"{Regex.Replace(gpu.Name, @"^(NVIDIA\s+)?(GeForce\s+)?", "")} · {gpu.VramTotalMb / 1024.0:0.0} GB");

        rFiles.Items.Clear();
        ResetScroll(rFiles);
        List<CatalogFile> files = data.FilesOf(r).ToList();
        foreach (CatalogFile d in files)
        {
            CatalogFile file = d;
            rFiles.Items.Add(Row(file, 46, (g, rect) => DrawRecipeFile(g, rect, file)));
        }
        List<CatalogFile> missing = files.Where(d => !d.Exists).ToList();
        Report(rFilesInfo, $"zusammen {Gb(files.Sum(d => d.Size))}" + (missing.Count > 0 ? $"  ·  es fehlen {missing.Count} ({Gb(missing.Sum(d => d.Size))})" : "  ·  alles da"),
               missing.Count > 0 ? K.Red : K.Dimmed);
        rLoadMissing.IsVisible = missing.Count > 0;
        rLoadMissing.IsEnabled = missing.Any(d => d.Url != null) && running == null;

        rOn.IsChecked = !r.Disabled;
        rDefault.Content = NoKeys($"Standard im Bereich „{r.Area}“");
        rDefault.IsChecked = r.IsDefault;
        BuildSampler(r);
        ownStyles = r.OwnStyles.Select(n => (n, n)).ToList();
        BuildStyles(r);
        rDefaultStyle.SelectedIndex = r.DefaultStyle == r.DefaultStyleRecipe ? 0
            : r.DefaultStyle.Length == 0 ? 1 : Math.Max(0, rDefaultStyle.Items.IndexOf(r.DefaultStyle));
        rRemove.IsVisible = r.IsOwn;
        Report(status, "", K.Dimmed);
    }

    /// <summary>Unter dem Prompt-Hinweis: eigene Fassung oder Text aus recipe.json; „Text aus dem Rezept“ nur bei eigener Fassung.</summary>
    private void ShowHintInfo()
    {
        if (current is not RecipeItem { R: var r }) return;
        bool own = Lf(rHint.Text ?? "") != Lf(r.PromptHintRecipe);
        Report(rHintInfo, own ? "Eigene Fassung – wird in recipes.local.json gespeichert." : "Text aus recipe.json – hier bearbeiten, dann „Speichern“.",
               own ? K.Yellow : K.Dimmed);
        rHintReset.IsEnabled = own;
    }

    private static string Lf(string t) => t.Replace("\r\n", "\n").Trim();

    private void BuildSampler(CatalogRecipe r)
    {
        rSampler.Children.Clear();
        rSampler.RowDefinitions.Clear();
        samplerFields.Clear();
        void Put(Control c, int column, int row)
        {
            while (rSampler.RowDefinitions.Count <= row) rSampler.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetColumn(c, column);
            Grid.SetRow(c, row);
            rSampler.Children.Add(c);
        }
        string[] columns = { "Knoten", "Schritte", "CFG", "Sampler", "Scheduler", "Denoise" };
        for (int c = 0; c < columns.Length; c++)
        {
            TextBlock h = Label(columns[c], K.Dimmed);
            h.Margin = new Thickness(0, 0, 6, 2);
            Put(h, c, 0);
        }
        bool multipleWf = r.Sampler.Select(s => s.Workflow).Distinct().Count() > 1;
        int textLine = 1;
        foreach (CatalogSampler s in r.Sampler)
        {
            // Haupt-Workflow ohne Vorsilbe, Varianten (workflow_photo.json) mit "photo: "
            string name = (multipleWf && s.Workflow != "workflow.json" ? Path.GetFileNameWithoutExtension(s.Workflow).Replace("workflow_", "") + ": " : "") + Short(s.NodeType) + " " + s.Id;
            TextBlock l = Label(name, K.Text);
            l.VerticalAlignment = VerticalAlignment.Center;
            l.Margin = new Thickness(0, 3, 10, 3);
            Tip(l, $"{s.NodeType} (Knoten {s.Id} in {s.Workflow})");
            Put(l, 0, textLine);
            int column = 1;
            foreach (string fieldControl in new[] { "steps", "cfg", "sampler_name", "scheduler", "denoise" })
            {
                if (s.Values.TryGetValue(fieldControl, out object? original))
                {
                    object val = s.Local.GetValueOrDefault(fieldControl) ?? original;
                    Control c = Field(fieldControl, val);
                    c.VerticalAlignment = VerticalAlignment.Center;
                    c.HorizontalAlignment = HorizontalAlignment.Left;
                    c.Margin = new Thickness(0, 2, 6, 2);
                    Mark(c, s, fieldControl);
                    string fc = fieldControl;
                    if (c is NumericUpDown n) n.ValueChanged += (_, _) => { Mark(c, s, fc); MarkChanged(); };
                    else c.PropertyChanged += (_, e) => { if (e.Property == ComboBox.TextProperty) { Mark(c, s, fc); MarkChanged(); } };
                    Put(c, column, textLine);
                    samplerFields.Add((s, fieldControl, c));
                }
                column++;
            }
            textLine++;
        }
        if (r.Sampler.Count == 0)
        {
            TextBlock none = Label("Dieses Rezept hat keine einstellbaren Sampler-Werte.", K.Dimmed);
            Grid.SetColumnSpan(none, 6);
            Put(none, 0, 1);
        }
        rRecipeValues.IsEnabled = r.Sampler.Any(s => s.Local.Count > 0);
    }

    private static string Short(string type) => type switch
    {
        "KSamplerSelect" => "Sampler", "CFGGuider" => "CFG", "KSamplerAdvanced" => "KSampler+", _ => type.Replace("Scheduler", "Sched."),
    };

    private static Control Field(string fieldControl, object val)
    {
        double z = val is double d ? d : double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p) ? p : 0;
        switch (fieldControl)
        {
            case "steps":
            {
                NumericUpDown n = Number(1, 500);
                n.Width = 64;
                n.Value = (decimal)Math.Clamp(z, 1, 500);
                return n;
            }
            case "cfg":
            case "denoise":
            {
                bool cfg = fieldControl == "cfg";
                NumericUpDown n = Decimal(0, cfg ? 50 : 1, cfg ? 0.5m : 0.05m);
                n.Width = 70;
                n.Value = (decimal)Math.Clamp(z, 0, cfg ? 50 : 1);
                return n;
            }
            default:
            {
                ComboBox c = EditableDropdown(fieldControl == "sampler_name" ? 130 : 112);
                foreach (string e in fieldControl == "sampler_name" ? ImageCatalog.Sampler : ImageCatalog.Scheduler) c.Items.Add(e);
                c.Text = val.ToString();
                return c;
            }
        }
    }

    private static object FieldValue(Control c) => c is NumericUpDown n ? (double)(n.Value ?? 0) : ((c as ComboBox)?.Text ?? "").Trim();

    private static bool Same(object a, object b) =>
        a is double x && b is double y ? Math.Abs(x - y) < 1e-6 : string.Equals(a.ToString(), b.ToString(), StringComparison.Ordinal);

    /// <summary>Eigene Werte gelb, Rezeptwerte normal.</summary>
    private static void Mark(Control c, CatalogSampler s, string fieldControl) =>
        c.Fg(Same(FieldValue(c), s.Values[fieldControl]) ? K.Text : K.Yellow);

    private void SamplerRecipeValues()
    {
        foreach (var (s, fieldControl, c) in samplerFields)
        {
            object o = s.Values[fieldControl];
            if (c is NumericUpDown n) n.Value = Math.Clamp((decimal)(o is double d ? d : 0), n.Minimum, n.Maximum);
            else if (c is ComboBox cb) cb.Text = o.ToString();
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
                object w = FieldValue(c);
                if (w is string t && t.Length == 0) continue;
                var k = nodes.TryGetValue((s.Workflow, s.Id), out var exists) ? exists : nodes[(s.Workflow, s.Id)] = new();
                if (!Same(w, s.Values[fieldControl])) k[fieldControl] = w;
            }
            bool on = rDefault.IsChecked == true;
            bool? isDefault = on == r.DefaultRecipe ? null : on;
            string? stdStyle = rDefaultStyle.SelectedIndex switch { <= 0 => null, 1 => "", _ => rDefaultStyle.SelectedItem as string };
            bool likeRecipe = stdStyle == null || stdStyle == r.DefaultStyleRecipe;
            // eigener Prompt-Hinweis nur, wenn er vom Text in recipe.json abweicht (leer = der aus recipe.json)
            string hint = Lf(rHint.Text ?? "");
            string? promptHint = hint.Length == 0 || hint == Lf(r.PromptHintRecipe) ? null : hint;
            ImageCatalog.SaveOverride(r.Name, rOn.IsChecked != true, isDefault, nodes,
                ownStyles.Select(x => (x.Name, x.Extra, (double?)null)).ToList(), stdStyle, likeRecipe, promptHint);
            if (on && !r.IsDefault) ImageCatalog.DefaultExclusive(data, r);
            changed = false;
            restartImageMcp();
            await ReloadAsync(r.Name);
            Report(status, "Gespeichert in ComfyUI-MCP/recipes.local.json – der Bild-MCP ist neu gestartet (im Chat ggf. die Werkzeugliste neu laden).", K.Green);
        }
        catch (Exception ex) { Report(status, ex.Message, K.Red); }
    }

    /// <summary>Stil-Chips (eigene mit ✕), Auswahl passender Stil-Extras, Standard-Stil.</summary>
    private void BuildStyles(CatalogRecipe r)
    {
        bool was = filling;
        filling = true;
        try
        {
            rStyles.Children.Clear();
            var own = ownStyles.Select(x => x.Name).ToHashSet();
            var fromRecipe = r.Styles.Where(x => !own.Contains(x)).ToList();
            rRecipeStyles.Text = fromRecipe.Count > 0 ? "aus dem Rezept: " + string.Join(", ", fromRecipe) : "aus dem Rezept: keine";
            foreach (var (name, extra) in ownStyles)
            {
                Border c = Chip(name + "  ✕", K.Accent, "Eigener Stil (Extra „" + extra + "“) – klicken zum Entfernen");
                c.Cursor = new Cursor(StandardCursorType.Hand);
                string n = name;
                c.PointerPressed += (_, _) => { ownStyles.RemoveAll(x => x.Name == n); BuildStyles(r); MarkChanged(); };
                rStyles.Children.Add(c);
            }
            rStyles.IsVisible = rStyles.Children.Count > 0;

            rNewStyle.Items.Clear();
            foreach (CatalogExtra x in data.Extras.Where(x => x.Kind == "style" && x.Loras.Any(l => l.Family == r.Family && l.Exists) && !own.Contains(x.Name) && !r.Styles.Contains(x.Name)))
                rNewStyle.Items.Add(new ExtraChoice(x));
            rNewStyle.IsVisible = rAddStyle.IsVisible = rNewStyle.Items.Count > 0;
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
        Report(status, $"Stil „{w.X.Name}“ hinzugefügt – „Speichern“ übernimmt ihn. Im Chat: stil = {w.X.Name}, oder als Standard-Stil immer.", K.Dimmed);
    }

    private async Task CopyRecipeAsync()
    {
        if (current is not RecipeItem { R: var r }) return;
        if (changed) { Report(status, "Bitte erst speichern oder verwerfen – kopiert wird der gespeicherte Stand.", K.Yellow); return; }
        string[] t = r.Name.Split('-');
        string basis = t.Length >= 3 ? $"{t[0]}-{string.Join("-", t[1..^1])}_eigen-{t[^1]}" : r.Name + "-eigen";
        string suggestion = basis;
        for (int i = 2; data.Recipes.Any(x => x.Name == suggestion); i++) suggestion = basis.Replace("_eigen", "_eigen" + i);
        bool hasOverrides = r.Sampler.Any(s => s.Local.Count > 0) || r.OwnStyles.Count > 0 || r.DefaultStyle != r.DefaultStyleRecipe || r.OwnPromptHint;
        if (await CopyRecipeWindow.ShowAsync(this, suggestion, r.Title + " (eigen)", r.Usage, hasOverrides) is not { } d) return;
        if (data.Recipes.Any(x => x.Name == d.Name)) { Report(status, $"„{d.Name}“ gibt es schon.", K.Red); return; }
        try
        {
            ImageCatalog.CopyRecipe(r, d.Name, d.Title, d.Usage, d.Overrides);
            restartImageMcp();
            await ReloadAsync(d.Name);
            Report(status, $"Eigenes Rezept „{d.Name}“ angelegt (Ordner recipes/{d.Name}). Der Bild-MCP bietet es im Bereich „{r.Area}“ an.", K.Green);
        }
        catch (Exception ex) { Report(status, ex.Message, K.Red); }
    }

    private async Task RemoveRecipeAsync()
    {
        if (current is not RecipeItem { R: var r } || !r.IsOwn) return;
        if (!await OkCancel($"Eigenes Rezept „{r.Name}“ entfernen (Ordner in den Papierkorb)?", HintKind.Warning)) return;
        try
        {
            FileOps.Trash(r.Folder);
            ImageCatalog.SaveOverride(r.Name, false, null, new(), new(), null, true);
            changed = false;
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { Report(status, ex.Message, K.Red); }
    }

    private static void DrawRecipeFile(DrawingContext g, Rect r, CatalogFile d)
    {
        Draw.Text(g, d.Exists ? "✓" : "✗", new Rect(8, 5, 20, 22), d.Exists ? K.Green : K.Red);
        string size = d.Size > 0 ? Gb(d.Size) : "";
        double gb = Draw.Width(size, Draw.Small) + 8;
        Draw.Text(g, d.Name, new Rect(30, 5, r.Width - 30 - gb - 6, 22), K.Text);
        string sub = d.Folder + (d.Recipes.Count > 1 ? $"  ·  auch in {d.Recipes.Count - 1} weiteren Rezepten" : "") +
                     (d.Exists ? "" : d.Url != null ? "  ·  fehlt, Quelle bekannt" : "  ·  fehlt, keine Quelle");
        Draw.Text(g, sub, new Rect(30, 25, r.Width - 36, 18), d.Exists ? K.Dimmed : K.Red, Draw.Small);
        Draw.Text(g, size, new Rect(r.Width - gb - 4, 7, gb, 20), d.Exists ? K.Dimmed : K.Red, Draw.Small, right: true);
    }

    // ---------------------------------------------------------------- Datei

    private void ShowFile(CatalogFile d)
    {
        title.Text = d.Name;
        subtitle.Text = $"models/{d.Folder}/{d.FileName}" + (d.Size > 0 ? $"  ·  {Gb(d.Size)}" : "");
        AddChip(d.Exists ? Chip("vorhanden ✓", K.Green) : Chip("fehlt", K.Red));
        if (d.Internal) AddChip(Chip("ComfyUI intern", K.Dimmed, "Gehört zu ComfyUI selbst (z. B. Vorschau-Decoder) – nicht löschen"));
        if (d.Purpose != null) AddChip(Chip("Bild-MCP", K.Dimmed, d.Purpose + " – nicht löschen"));
        else if (!d.Used) AddChip(Chip("von keinem Rezept genutzt", K.Yellow, "Kann gelöscht werden, wenn du es nicht selbst in ComfyUI brauchst"));
        if (d.Recipes.Count > 0) AddChip(Chip($"{d.Recipes.Count} Rezept{(d.Recipes.Count == 1 ? "" : "e")}", K.Text));
        if (d.Characters.Count > 0) AddChip(Chip("Figur-LoRA", K.Blue));
        if (d.Extras.Count > 0) AddChip(Chip("Extra-LoRA", K.Blue));
        if (d.License != null) AddChip(Chip("Lizenz " + d.License, K.Dimmed));

        var users = new List<object>();
        foreach (string n in d.Recipes) if (data.Recipes.FirstOrDefault(r => r.Name == n) is CatalogRecipe r) users.Add(r);
        foreach (string n in d.Characters) if (data.Characters.FirstOrDefault(f => f.Name == n) is CatalogCharacter f) users.Add(f);
        foreach (string n in d.Extras) if (data.Extras.FirstOrDefault(x => x.Name == n) is CatalogExtra x) users.Add(x);
        if (users.Count == 0) users.Add(d.Internal ? "ComfyUI selbst" : "– niemand –");
        dUsers.Items.Clear();
        ResetScroll(dUsers);
        foreach (object o in users)
        {
            object u = o;
            dUsers.Items.Add(Row(u, 30, (g, r) => DrawUser(g, r, u)));
        }

        var q = new List<string>();
        if (d.Url != null) q.Add("Download: " + d.Url);
        if (d.Sha256 != null) q.Add("SHA256: " + d.Sha256);
        if (d.License != null) q.Add("Lizenz: " + d.License + " (Details auf der Seite)");
        if (q.Count == 0) q.Add("Keine Quelle in models.json bekannt – die Datei wurde von Hand oder über eine Adresse geladen.");
        dSource.Text = string.Join("\n\n", q);
        string? page = d.Page == null ? null : CivitaiUrl(d.Page) ?? (d.Page.StartsWith("http") ? d.Page : null);
        dPage.IsVisible = page != null;
        dPage.Content = new TextBlock { Text = "Seite öffnen: " + page, TextWrapping = TextWrapping.Wrap };
        dPage.Tag = page;

        dLoad.IsVisible = !d.Exists;
        dLoad.IsEnabled = d.Url != null && running == null;
        dVerify.IsVisible = d.Exists && d.Sha256 != null;
        dVerify.IsEnabled = running == null;
        dExplorer.IsEnabled = d.Exists;
        dDelete.IsVisible = d.Exists && !d.Internal;
        Report(status, !d.Exists && d.Url == null ? "Keine Download-Quelle bekannt – Datei von Hand nach " + Path.Combine(data.ModelsFolder, d.Folder) + " legen." : "", K.Dimmed);
    }

    private void DrawUser(DrawingContext g, Rect r, object o)
    {
        (string a, string b) = o switch
        {
            CatalogRecipe rc => ("Rezept", $"{rc.Title}  ({rc.Name})"),
            CatalogCharacter f => ("Figur", f.Label),
            CatalogExtra x => ("Extra", $"{x.Label}  ({data.ExtraKinds.GetValueOrDefault(x.Kind) ?? x.Kind})"),
            _ => ("", o.ToString() ?? ""),
        };
        Draw.Text(g, a, new Rect(8, 0, 64, r.Height), K.Dimmed, vcenter: true);
        Draw.Text(g, b, new Rect(76, 0, r.Width - 80, r.Height), K.Text, vcenter: true);
    }

    private async Task DeleteFileAsync()
    {
        if (current is not FileItem { D: var d } || !d.Exists || d.Internal) return;
        string text = $"{d.Name} ({Gb(d.Size)}) in den Papierkorb legen?";
        if (d.Recipes.Count > 0) text += $"\n\nAchtung: {d.Recipes.Count} Rezept(e) brauchen die Datei und funktionieren danach nicht mehr:\n" +
                                         string.Join("\n", d.Recipes.Take(8).Select(n => "  • " + n)) + (d.Recipes.Count > 8 ? "\n  • …" : "");
        if (d.Characters.Count > 0) text += "\n\nDie Figur(en) " + string.Join(", ", d.Characters) + " nutzen sie als LoRA.";
        if (!await OkCancel(text, d.Used ? HintKind.Warning : HintKind.Info)) return;
        try
        {
            FileOps.Trash(d.FullPath);
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { Report(status, ex.Message, K.Red); }
    }

    // ---------------------------------------------------------------- Figur

    private void ShowCharacter(CatalogCharacter f)
    {
        title.Text = LabelOf(f.Label, f.Name);
        subtitle.Text = $"{f.Name}  ·  characters/{Path.GetFileName(f.Folder)}/character.json";
        Report(status, "", K.Dimmed);
        JsonObject j;
        try { j = ImageCatalog.ReadCharacter(f); }
        catch (Exception ex) { Report(status, ex.Message, K.Red); return; }
        fLabel.Text = j["display_name"]?.ToString() ?? "";
        fAliases.Text = j["aliases"] is JsonArray a ? string.Join(", ", a.Select(x => x?.ToString())) : "";
        fAdult.IsChecked = j["adult"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
        fGender.SelectedIndex = Math.Max(0, Array.FindIndex(ImageCatalog.Genders, g => g.Key == j["gender"]?.ToString()));
        fDescription.Text = j["description"]?.ToString() ?? "";
        fOutfits.Text = j["outfits"] is JsonObject o ? string.Join("\n", o.Select(x => $"{x.Key}: {x.Value}")) : "";

        BuildLoras(fLoras, f.Loras, LabelOf(f.Label, f.Name), loraFields, "Keine LoRA – die Figur wird nur über die Beschreibung gemalt (begrenzte Ähnlichkeit).");

        ShowCharacterImage(f);
    }

    /// <summary>Bild der Figur wie im Chat: reference.png, sonst Vorschau von Civitai (notfalls vom Bild-MCP geholt).
    /// Freizügige Vorschauen (nsfwLevel ≥ 4) erscheinen unscharf; ein Klick zeigt sie.</summary>
    private async void ShowCharacterImage(CatalogCharacter f)
    {
        imageLoad?.Cancel();
        var cts = imageLoad = new CancellationTokenSource();
        SetCharacterImage(null, false);
        fNoImage.Text = "Bild wird geladen …";
        (byte[] Data, int NsfwLevel)? pic;
        try { pic = await ImageCatalog.CharacterImageAsync(f, imageMcp, cts.Token); }
        catch (OperationCanceledException) { return; }
        if (cts.IsCancellationRequested || closed) return;

        Bitmap? image = null;
        if (pic is { } p)
            try { image = new Bitmap(new MemoryStream(p.Data)); } catch { }
        if (image == null)
        {
            SetCharacterImage(null, false);
            fNoImage.Text = imageMcp.Ready
                ? "Kein Referenzbild (reference.png) und keine Vorschau von Civitai (kein Link oder Civitai nicht erreichbar)."
                : "Kein Referenzbild (reference.png). Die Vorschau von Civitai holt der Bild-MCP, sobald er läuft.";
            return;
        }
        SetCharacterImage(image, pic!.Value.NsfwLevel >= 4);
    }

    /// <summary>Bild zeigen (null = keins); veiled = unscharf mit Hinweis, bis es angeklickt wird.</summary>
    private void SetCharacterImage(Bitmap? image, bool veiled)
    {
        (fImage.Source as IDisposable)?.Dispose();
        fImage.Source = image;
        imageVeiled = image != null && veiled;
        fImage.Effect = imageVeiled ? new BlurEffect { Radius = 40 } : null;
        fImageBack.IsVisible = image != null;
        fImageBack.Cursor = imageVeiled ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        fNoImage.Cursor = fImageBack.Cursor;
        fNoImage.IsVisible = image == null || imageVeiled;
        if (imageVeiled) fNoImage.Text = "Freizügige Vorschau – zum Anzeigen anklicken.";
    }

    private void RevealCharacterImage()
    {
        if (!imageVeiled) return;
        imageVeiled = false;
        fImage.Effect = null;
        fImageBack.Cursor = Cursor.Default;
        fNoImage.Cursor = Cursor.Default;
        fNoImage.IsVisible = false;
    }

    private async Task SaveCharacterAsync()
    {
        if (current is not CharacterItem { F: var f }) return;
        if ((fLabel.Text ?? "").Trim().Length == 0) { Report(status, "Bitte einen Anzeigenamen angeben.", K.Red); return; }
        try
        {
            JsonObject j = ImageCatalog.ReadCharacter(f);
            j["display_name"] = (fLabel.Text ?? "").Trim();
            j["aliases"] = new JsonArray((fAliases.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => (JsonNode)x).ToArray());
            j["adult"] = fAdult.IsChecked == true;
            j["gender"] = ImageCatalog.Genders[Math.Max(0, fGender.SelectedIndex)].Key;
            j["description"] = (fDescription.Text ?? "").Trim();
            var outfits = new JsonObject();
            foreach (string textLine in (fOutfits.Text ?? "").Split('\n'))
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
            Report(status, "Gespeichert (vorherige Fassung: character.json.bak) – der Bild-MCP ist neu gestartet.", K.Green);
        }
        catch (Exception ex) { Report(status, ex.Message, K.Red); }
    }

    /// <summary>
    /// Je LoRA ein Block mit festen Plätzen: oben Familie, Datei (✓/✗) und Stärke, darunter Auslöser und Quelle mit Link
    /// „Seite öffnen“ bzw. „Auf Civitai suchen“. Drei Blöcke passen ohne Bildlaufleiste in die Karte.
    /// </summary>
    private void BuildLoras(Canvas target, List<CatalogLora> loras, string searchName, List<(CatalogLora, NumericUpDown, TextBox, TextBox)> fields, string empty)
    {
        target.Children.Clear();
        fields.Clear();
        if (loras.Count == 0)
        {
            At(target, Label(empty, K.Dimmed), 0, 4);
            target.Height = 30;
            return;
        }
        const int blockH = 76, w = GW - 28 - 20;
        int y = 0;
        foreach (CatalogLora l in loras)
        {
            Canvas b = At(target, new Canvas(), 0, y, w, blockH - 8);
            y += blockH;
            TextBlock header = At(b, Label($"{l.Family}   {(l.Exists ? "✓" : "✗ fehlt:")} {l.FileName}", l.Exists ? K.Text : K.Red, bold: true, trim: true), 0, 4, w - 170, 22);
            Tip(header, header.Text);
            Caption(b, "Stärke", w - 140, -3);
            NumericUpDown st = At(b, Decimal(0, 3, 0.05m), w - 76, 0, 76, 32);
            st.Value = (decimal)Math.Clamp(l.Strength, 0, 3);
            Caption(b, "Auslöser", 0, 32);
            TextBox tr = At(b, Input("Auslösewörter"), 70, 32, 380, 32);
            tr.Text = l.Trigger;
            Caption(b, "Quelle", 466, 32);
            TextBox qu = At(b, Input("Link zur Download-Seite, z. B. https://civitai.com/models/…"), 520, 32, w - 520 - 140, 32);
            qu.Text = l.Source;
            HyperlinkButton link = At(b, Link(), w - 128, 38);
            void SetLink()
            {
                string? url = CivitaiUrl(qu.Text ?? "");
                link.Content = url != null ? "Seite öffnen" : "Auf Civitai suchen";
                link.Tag = url ?? "https://civitai.com/search/models?sortBy=models_v9&query=" + Uri.EscapeDataString(searchName.Split('(')[0].Trim());
            }
            SetLink();
            link.Click += (_, _) => { if (link.Tag is string u) Open(u); };
            st.ValueChanged += (_, _) => MarkChanged();
            tr.OnText(() => MarkChanged());
            qu.OnText(() => { SetLink(); MarkChanged(); });
            fields.Add((l, st, tr, qu));
        }
        target.Height = y;
    }

    private static void ApplyLoras(JsonObject j, List<(CatalogLora L, NumericUpDown Strength, TextBox Trigger, TextBox Source)> fields)
    {
        if (j["loras"] is not JsonObject loras) return;
        foreach (var (l, st, tr, qu) in fields)
            if (loras[l.Family] is JsonObject lo)
            {
                lo["strength"] = Math.Round((double)(st.Value ?? 0), 2);
                lo["trigger"] = (tr.Text ?? "").Trim();
                string source = (qu.Text ?? "").Trim();
                if (source.Length > 0) lo["_source"] = source; else lo.Remove("_source");
            }
    }

    // ---------------------------------------------------------------- Extra

    private void ShowExtra(CatalogExtra x)
    {
        title.Text = LabelOf(x.Label, x.Name);
        subtitle.Text = $"{x.Name}  ·  extras/{Path.GetFileName(x.Folder)}/extra.json";
        xChat.Text = $"Parameter extras, z. B. „extras: {x.Name}“ – mehrere mit Komma.\n\n" +
                     $"Bei Figuren auch als Outfit: „maid: extra:{x.Name}, white thighhighs“.\n\n" +
                     "Die Auslösewörter setzt der Bild-MCP selbst. Die Beschreibung sieht die KI bei der Auswahl – je klarer sie ist, " +
                     "desto eher nimmt die KI das Extra nur dann, wenn es passt.";
        Report(status, "", K.Dimmed);
        JsonObject j;
        try { j = ImageCatalog.ReadJson(x.FileName); }
        catch (Exception ex) { Report(status, ex.Message, K.Red); return; }
        xLabel.Text = j["display_name"]?.ToString() ?? "";
        xDescription.Text = j["description"]?.ToString() ?? "";
        xTags.Text = j["tags"]?.ToString() ?? "";
        xKind.Items.Clear();
        foreach (var (k, v) in data.ExtraKinds) xKind.Items.Add(new KindEntry(k, v));
        xKind.SelectedItem = xKind.Items.OfType<KindEntry>().FirstOrDefault(a => a.Key == x.Kind) ?? xKind.Items.OfType<KindEntry>().LastOrDefault();
        BuildLoras(xLoras, x.Loras, LabelOf(x.Label, x.Name), extraFields, "Keine LoRA – es werden nur die Ersatz-Tags genommen.");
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
            string label = (xLabel.Text ?? "").Trim(), tags = (xTags.Text ?? "").Trim();
            j["display_name"] = label.Length > 0 ? label : x.Name;
            j["description"] = (xDescription.Text ?? "").Trim();
            if (tags.Length > 0) j["tags"] = tags; else j.Remove("tags");
            if (xKind.SelectedItem is KindEntry a) j["kind"] = a.Key;
            ApplyLoras(j, extraFields);
            ImageCatalog.WriteJson(x.FileName, j);
            changed = false;
            restartImageMcp();
            await ReloadAsync("x:" + x.Name);
            Report(status, "Gespeichert – der Bild-MCP ist neu gestartet.", K.Green);
        }
        catch (Exception ex) { Report(status, ex.Message, K.Red); }
    }

    private async Task RemoveExtraAsync()
    {
        if (current is not ExtraItem { X: var x }) return;
        var own = x.Loras.Where(l => l.Exists && data.Files.GetValueOrDefault(l.Key) is CatalogFile d && d.Extras.All(n => n == x.Name) && d.Characters.Count == 0 && d.Recipes.Count == 0)
                         .Select(l => data.Files[l.Key]).ToList();
        bool styleUsers = data.Recipes.Any(r => r.OwnStyles.Count > 0);
        string text = $"Extra „{x.Label}“ entfernen (Ordner in den Papierkorb)?" +
                      (own.Count > 0 ? "\n\nAuch die LoRA-Datei(en) in den Papierkorb legen?\n" + string.Join("\n", own.Select(d => $"  • {d.Name} ({Gb(d.Size)})")) +
                                       "\n\nJa = Extra und LoRA   ·   Nein = nur das Extra" : "") +
                      (styleUsers ? "\n\nHinweis: Wird es in einem Rezept als Stil genutzt, dort den Stil entfernen." : "");
        bool withLoras;
        if (own.Count > 0)
        {
            if (await YesNoCancel(text) is not bool yes) return;
            withLoras = yes;
        }
        else
        {
            if (!await OkCancel(text, HintKind.Warning)) return;
            withLoras = false;
        }
        try
        {
            FileOps.Trash(x.Folder);
            if (withLoras) foreach (CatalogFile d in own) FileOps.Trash(d.FullPath);
            changed = false;
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { Report(status, ex.Message, K.Red); }
    }

    // ---------------------------------------------------------------- Civitai

    private async Task CivitaiAsync(string kind)
    {
        List<string> fam = data.Families.Where(Civitai.Base.ContainsKey).ToList();
        if (fam.Count == 0) { await Dialog("Keine Rezept-Familie mit vollständigen Modellen gefunden – erst Bildmodelle laden.", HintKind.Info, 0, "OK"); return; }
        string? created = await CivitaiWindow.ShowAsync(this, fam, data.ModelsFolder, kind, openKeys);
        if (created == null || closed) return;
        restartImageMcp();
        bool character = created.EndsWith("character.json", StringComparison.OrdinalIgnoreCase);
        string name = Path.GetFileName(Path.GetDirectoryName(created)!);
        ApplyView(character ? View.Characters : View.Extras);
        await ReloadAsync(character ? name : "x:" + name);
    }

    private async Task RemoveCharacterAsync()
    {
        if (current is not CharacterItem { F: var f }) return;
        // LoRA-Dateien, die keine andere Figur nutzt
        var own = f.Loras.Where(l => l.Exists && data.Files.GetValueOrDefault(l.Key) is CatalogFile d && d.Characters.All(x => x == f.Name) && d.Recipes.Count == 0)
                         .Select(l => data.Files[l.Key]).ToList();
        string text = $"Figur „{f.Label}“ entfernen (Ordner {f.Folder} in den Papierkorb)?" +
                      (own.Count > 0 ? "\n\nAuch die LoRA-Datei(en) in den Papierkorb legen?\n" + string.Join("\n", own.Select(d => $"  • {d.Name} ({Gb(d.Size)})")) +
                                       "\n\nJa = Figur und LoRA   ·   Nein = nur die Figur" : "");
        bool withLoras;
        if (own.Count > 0)
        {
            if (await YesNoCancel(text) is not bool yes) return;
            withLoras = yes;
        }
        else
        {
            if (!await OkCancel(text, HintKind.Warning)) return;
            withLoras = false;
        }
        try
        {
            FileOps.Trash(f.Folder);
            if (withLoras) foreach (CatalogFile d in own) FileOps.Trash(d.FullPath);
            changed = false;
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { Report(status, ex.Message, K.Red); }
    }

    // ================================================================== Knöpfe links

    private async Task LinksAAsync()
    {
        switch (view)
        {
            case View.Recipes:
                await LoadMissingAsync(data.Missing);
                break;
            case View.Models:
                if (await UrlWindow.ShowAsync(this, FolderList(), folderOnly: false) is not { } d) return;
                string url = d.Address, folder = d.Folder;
                string? name = d.FileName;
                string shown = name ?? Path.GetFileName(new Uri(ImageCatalog.DownloadUrl(url)).AbsolutePath);
                Enqueue(new WorkItem($"lade {shown} nach {folder}", (p, ct) => ImageCatalog.DownloadUrlAsync(url, data.ModelsFolder, folder, name, p, ct)));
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
                FileOps.ShowInFolder(Path.Combine(Paths.Mcp, "recipes"));
                break;
            case View.Models:
            {
                IReadOnlyList<IStorageFile> picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Modelldatei(en) wählen", AllowMultiple = true, SuggestedStartLocation = await StartFolderAsync(),
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Modelle") { Patterns = new[] { "*.safetensors", "*.ckpt", "*.pt", "*.pth", "*.gguf", "*.bin" } },
                        new FilePickerFileType("Alle Dateien") { Patterns = new[] { "*" } },
                    },
                });
                var sources = picked.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
                if (sources.Count == 0) return;
                if (await UrlWindow.ShowAsync(this, FolderList(), folderOnly: true) is not { } od) return;
                string target = Path.Combine(data.ModelsFolder, od.Folder);
                foreach (string source in sources)
                {
                    string q = source;
                    Enqueue(new WorkItem($"verschiebe {Path.GetFileName(q)} nach {od.Folder}", (_, _) => Task.Run(() =>
                    {
                        Directory.CreateDirectory(target);
                        File.Move(q, Path.Combine(target, Path.GetFileName(q)), false);   // über Laufwerke hinweg: kopiert und löscht
                    })));
                }
                break;
            }
            case View.Characters:
                await SetupLoraAsync();
                break;
            default:
                Directory.CreateDirectory(ImageCatalog.ExtraFolder);
                FileOps.ShowInFolder(ImageCatalog.ExtraFolder);
                break;
        }
    }

    private async Task<IStorageFolder?> StartFolderAsync() =>
        await StorageProvider.TryGetFolderFromPathAsync(Directory.Exists(Paths.Downloads) ? Paths.Downloads : Paths.Root);

    private List<string> FolderList()
    {
        var l = Directory.Exists(data.ModelsFolder)
            ? Directory.GetDirectories(data.ModelsFolder).Select(Path.GetFileName).OfType<string>().ToList()
            : new List<string>();
        foreach (string s in new[] { "checkpoints", "diffusion_models", "loras", "text_encoders", "vae", "upscale_models", "controlnet" })
            if (!l.Contains(s)) l.Add(s);
        return l.Where(x => x is not "configs" and not "vae_approx").OrderBy(x => x).ToList();
    }

    /// <summary>Neue Charakter-LoRA: setup_character.py im Terminalfenster (fragt Name und Auslöser), danach neu einlesen.</summary>
    private async Task SetupLoraAsync()
    {
        string script = Path.Combine(Paths.Mcp, "setup_character.py");
        if (!File.Exists(script)) { Report(status, "setup_character.py fehlt.", K.Red); return; }
        IReadOnlyList<IStorageFile> picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Charakter-LoRA auswählen", AllowMultiple = true, SuggestedStartLocation = await StartFolderAsync(),
            FileTypeFilter = new[] { new FilePickerFileType("LoRA (*.safetensors)") { Patterns = new[] { "*.safetensors" } } },
        });
        var files = picked.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (files.Count == 0) return;
        string command = $"{Platform.Quote(Paths.Python)} -I {Platform.Quote(script)} " + string.Join(" ", files.Select(Platform.Quote));
        try
        {
            headerInfo.Text = "Figur wird im Terminalfenster eingerichtet …";
            await Platform.TerminalAsync(command, "Figur einrichten", Paths.Mcp, Paths.Log("setup-character.log"));
            if (closed) return;
            restartImageMcp();
            await ReloadAsync();
        }
        catch (Exception ex) { headerInfo.Text = ex.Message; }
    }

    // ================================================================== Warteschlange (Downloads, Prüfen, Verschieben)

    private async Task LoadMissingAsync(IEnumerable<CatalogFile> files)
    {
        var load = files.Where(d => !d.Exists).DistinctBy(d => d.Key).ToList();
        var without = load.Where(d => d.Url == null).ToList();
        load = load.Where(d => d.Url != null).ToList();
        if (load.Count == 0)
        {
            if (without.Count > 0) await Dialog("Für diese Dateien ist keine Download-Quelle bekannt:\n" + string.Join("\n", without.Select(d => "  • " + d.Name)), HintKind.Info, 0, "OK");
            return;
        }
        long sum = load.Sum(d => d.Size);
        if (load.Count > 1 && !await OkCancel($"{load.Count} Dateien laden ({Gb(sum)})?\n\n" + string.Join("\n", load.Take(12).Select(d => $"  • {d.Name} ({Gb(d.Size)})")) +
                                              (load.Count > 12 ? "\n  • …" : "") + "\n\nDie Modelle stehen unter den Lizenzen ihrer Anbieter (Seite je Datei im Reiter „Modelle“).")) return;
        foreach (CatalogFile d in load)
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
            Dispatcher.UIThread.Post(() => Report(status, ok ? "Prüfsumme stimmt – die Datei ist unbeschädigt."
                                                             : $"Prüfsumme stimmt NICHT (ist {actual[..16]}…) – Datei beschädigt oder eine andere Version. Löschen und neu laden.",
                                                  ok ? K.Green : K.Red));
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
        loadStrip.IsVisible = true;
        bool reload = false;
        var error = new List<string>();
        try
        {
            while (queue.Count > 0 && !running.IsCancellationRequested)
            {
                WorkItem a = queue.Dequeue();
                int rest = queue.Count;
                string header = a.Text + (rest > 0 ? $"   (noch {rest} danach)" : "");
                loadText.Text = header;
                loadBar.Value = 0;
                var clock = Stopwatch.StartNew();
                var progress = new Progress<(long Read, long Total)>(x =>
                {
                    double mbs = x.Read / 1e6 / Math.Max(0.5, clock.Elapsed.TotalSeconds);
                    if (x.Total > 0) loadBar.Value = Math.Clamp(1000.0 * x.Read / x.Total, 0, 1000);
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
            if (!closed)
            {
                loadStrip.IsVisible = false;
                if (reload) { restartImageMcp(); await ReloadAsync(); }
                else if (current != null) Display(current);
                if (cancelled) headerInfo.Text = "Abgebrochen. Halb geladene Dateien (.part) liegen noch im models-Ordner.";
                if (error.Count > 0) await Dialog(string.Join("\n\n", error), HintKind.Warning, 0, "OK");
            }
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (!closeConfirmed && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            string? question = running != null ? "Es läuft noch ein Download. Abbrechen und schließen?"
                : changed ? "Die Änderungen sind noch nicht gespeichert. Verwerfen?"
                : null;
            if (question != null)
            {
                e.Cancel = true;
                _ = ConfirmCloseAsync(question);
            }
        }
    }

    private async Task ConfirmCloseAsync(string question)
    {
        if (!await YesNo(question)) return;
        queue.Clear();
        running?.Cancel();
        closeConfirmed = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        queue.Clear();
        running?.Cancel();
        imageLoad?.Cancel();
        (fImage.Source as IDisposable)?.Dispose();
        base.OnClosed(e);
    }
}
