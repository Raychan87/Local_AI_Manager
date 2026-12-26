using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// Modelle verwalten – ein Fenster mit Reitern je Engine: llama.cpp, Strata, exllamav3. Links die Modelle aus config.yaml
/// (und noch nicht eingetragene GGUF-Dateien bzw. EXL3-Ordner), rechts Fähigkeiten, Einstellungen (Kontext, KV-Cache …)
/// und der geschätzte bzw. gemessene Grafikspeicher. „Von Hugging Face“ sucht Modelle, zeigt Infos und je Variante, ob sie
/// in die Grafikkarte passt. Fehlt die Engine eines Reiters, bietet er die Installation an.
/// Nachbau des Windows-Fensters (Manager/Windows/LlamaManagerWindow*.cs) mit Avalonia, gleiche Aufteilung und gleiches Raster.
/// Die exllamav3-Teile stehen in LlamaManagerWindow.Exllama.cs.
/// </summary>
internal sealed partial class LlamaManagerWindow : Window
{
    private const long Reserve = LlamaModels.Reserve;   // für das System/Desktop auf der Grafikkarte freihalten
    private static readonly int[] ContextSteps = { 4, 8, 16, 32, 48, 64, 96, 128, 192, 256, 384, 512, 1024 };

    private readonly SwapClient swap;
    private readonly Func<bool, Task<bool>> restartSwap;   // (erst wenn frei?) → true = neu gestartet, false = vorgemerkt
    private readonly Func<Task> manageStrata;
    private readonly Func<Tool, Task> install;

    /// <summary>Reiter: welche Engine links in der Liste steht.</summary>
    private enum Engine { Llama, Strata, Exl, Flm, Basalt }
    private Engine engine = Engine.Llama;
    /// <summary>Reiter-Knöpfe; Tag = Engine. FastFlowLM nur, wenn eine passende NPU da ist (oder FastFlowLM installiert).</summary>
    private readonly List<Button> tabs = new();
    private readonly Button leftA, leftB;
    // Rechts, wenn die Engine des Reiters fehlt: Hinweis und „Installieren …“
    private readonly StackPanel missingPanel;
    private readonly TextBlock missingTitle, missingText;
    private readonly Button missingButton;

    // ------------------------------------------------------------------ Listeneinträge
    private abstract class Item { }
    private sealed class Header : Item { public string Text = ""; }
    private sealed class ModelItem : Item
    {
        public ConfigFile.Model Model = null!;
        public List<string>? Block;
        public LlamaSettings? E;
        public string? Group, Origin;
        /// <summary>ID des Grundmodells, wenn dieser Eintrag ein Alias ist.</summary>
        public string? AliasOf;
        public GgufInfo? Info, MmprojInfo;
        public bool FileMissing, MmprojMissing;
        public bool IsLlama => Model.Kind == "llama.cpp" && E != null;
        // exllamav3: Einstellungen, config.json und Größe der Gewichte
        public ExlSettings? X;
        public Exl3Config? XConfig;
        public long XWeights;
        public bool IsExl => X != null;
        // FastFlowLM: Tag des Modells und Angaben aus dem Katalog
        public string? FlmTag;
        public FlmModel? F;
        public bool IsFlm => Model.Kind == "FastFlowLM";
        // Basalt: Datei (relativ zu Data/Models/basalt) und Familie aus dem Katalog
        public string? BasaltFile;
        public BasaltFamily? B;
        public bool IsBasalt => Model.Kind == Basalt.Kind;
        public string Name => Model.Name ?? Model.Id;
    }
    private sealed class FileItem : Item { public string FileName = ""; public GgufInfo? Info; public long Size; }

    // ------------------------------------------------------------------ Steuerelemente
    private readonly ListBox list;
    private List<Item> entries = new();
    private TextBlock gpuText = null!;
    private Canvas detail = null!;
    private readonly Grid hf;
    private readonly Panel right;

    // Detail
    private TextBlock title = null!, subtitle = null!, warning = null!, hfRow = null!, runningText = null!;
    private StackPanel capabilities = null!;
    private HyperlinkButton sourceLink = null!;
    private Canvas settingsArea = null!;
    private TextBox name = null!, additional = null!, idField = null!;
    private ComboBox context = null!, cacheType = null!, flash = null!, mmproj = null!;
    private (string Item, string Path)? mmprojOutside;   // mmproj außerhalb des Modellordners: Listeneintrag → Pfad aus cmd
    private PlacementSwitch placement = null!;
    private NumericUpDown layers = null!, cpuMoe = null!, threads = null!, ttl = null!;
    /// <summary>Schichten des gewählten Modells (0 = unbekannt) – für den Text bei „GPU-Schichten“, wenn nicht einstellbar.</summary>
    private int layerCount;
    /// <summary>MoE-Feld zeigen (Modell hat Experten oder es ist schon etwas eingestellt).</summary>
    private bool moeShown;
    private TextBlock layersHint = null!, contextHint = null!, moeHint = null!;
    private TextBlock moeLabel = null!;
    private MemoryBar bar = null!;
    private TextBlock vramText = null!;
    private Button save = null!, discard = null!, measure = null!, remove = null!, fit = null!, mmprojLoad = null!, tune = null!;
    // Modelle, die kein llama.cpp sind (Strata): ID zum Kopieren und Angaben des Presets
    private Canvas infoArea = null!;
    private TextBlock infoSection = null!;
    private TextBox infoId = null!;
    private Grid infoTable = null!;
    private TextBlock detailStatus = null!;

    // Hugging Face
    private readonly TextBox hfSearch;
    private readonly ComboBox hfSort, hfPlacement, hfContext, hfMmproj;
    private CheckBox hfOnlyImage = null!, hfOnlyVideo = null!, hfOnlyAudio = null!;
    private Control hfFilterLine = null!;
    private readonly ListBox hfResults, hfVariants;
    private readonly TextBlock hfTitle, hfInfo, hfStatus;
    private readonly WrapPanel hfChips;
    private readonly HyperlinkButton hfLink;
    private readonly ProgressBar hfProgress;
    private readonly Button hfLoad, hfCancel;

    // ------------------------------------------------------------------ Zustand
    private Item? current;
    private LlamaSettings? edited;
    private bool changed, filling, switchingSelection, closed, closeConfirmed;
    private int lastSelection = -1;
    private GpuInfo? gpu;
    private HashSet<string> loaded = new();
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(3) };
    private CancellationTokenSource? hfCts, download;
    private GgufInfo? hfHeader;
    private HfModel? hfModel;
    private List<GgufVariant> hfMmprojList = new();
    private readonly Dictionary<string, HfModel> hfCache = new();

    /// <summary>Ob config.yaml geändert wurde (llama-swap ist dann schon neu gestartet).</summary>
    public bool MarkChanged { get; private set; }

    private long Budget => LlamaModels.Budget(gpu);

    public LlamaManagerWindow(SwapClient swap, Func<bool, Task<bool>> restartSwap, Func<Task> manageStrata, Func<Tool, Task> install, bool npu = false)
    {
        this.swap = swap;
        this.restartSwap = restartSwap;
        this.manageStrata = manageStrata;
        this.install = install;
        Title = AppInfo.Versioned(Lang.T("models.localAiManagerModels"));
        Icon = Ui.AppIcon();
        // Feste Größe: jede Karte hat ihren festen Platz, nichts verschiebt sich
        Width = 1344;
        Height = 840;
        CanResize = false;
        FontSize = Draw.FontSize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // ---------------- links: Reiter, Liste + zwei gleich breite Knöpfe nebeneinander
        var shown = new List<(Engine E, string Text)> { (Engine.Llama, "llama.cpp"), (Engine.Strata, "Strata") };
        // exllamav3 nur mit NVIDIA (oder wenn schon installiert), FastFlowLM nur mit passender NPU – wie im Statusfenster
        if (Updater.Shown(Tool.ExLlama)) shown.Add((Engine.Exl, "exllamav3"));
        if (Updater.Shown(Tool.Flm)) shown.Add((Engine.Flm, "FastFlowLM"));
        // Basalt nur mit NVIDIA Blackwell (oder wenn schon installiert)
        if (Updater.Shown(Tool.Basalt)) shown.Add((Engine.Basalt, "Basalt"));
        if (npu && shown.Any(t => t.E == Engine.Flm)) engine = Engine.Flm;
        var tabBar = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", shown.Select(_ => "*"))), ColumnSpacing = 6, Height = 38, Margin = new Thickness(0, 0, 0, 8) };
        for (int i = 0; i < shown.Count; i++)
        {
            Button b = MakeButton(shown[i].Text);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.VerticalAlignment = VerticalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.Padding = new Thickness(0);
            Engine nr = shown[i].E;
            b.Tag = nr;
            b.Click += async (_, _) => await SwitchEngineAsync(nr);
            Grid.SetColumn(b, i);
            tabBar.Children.Add(b);
            tabs.Add(b);
        }
        list = List();
        var leftButtons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, Height = 46, Margin = new Thickness(0, 8, 0, 0) };
        leftA = MakeButton("+ Hugging Face …", K.AccentDark);
        leftB = MakeButton(Lang.T("models.ggufFile"));
        foreach (Button b in new[] { leftA, leftB }) { b.HorizontalAlignment = HorizontalAlignment.Stretch; b.VerticalAlignment = VerticalAlignment.Stretch; }
        Grid.SetColumn(leftB, 1);
        leftButtons.Children.Add(leftA);
        leftButtons.Children.Add(leftB);
        var left = new DockPanel { Width = 360 - 18, Margin = new Thickness(12, 10, 6, 10) };
        DockPanel.SetDock(tabBar, Dock.Top);
        DockPanel.SetDock(leftButtons, Dock.Bottom);
        left.Children.Add(tabBar);
        left.Children.Add(leftButtons);
        left.Children.Add(list);

        // ---------------- rechts: Detailseite im festen Raster (LlamaManagerWindow.Layout.cs)
        right = new Panel { Margin = new Thickness(0, 10, 12, 10) };
        BuildDetail();

        // ================= Hugging Face: Listen wachsen mit dem Fenster =================
        hf = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,45*,Auto,Auto,55*,Auto,Auto,Auto,Auto"), IsVisible = false };
        hfSearch = Input(Lang.T("models.searchTermEG"), 470);
        hfSort = Dropdown(140, "Downloads", "Likes", Lang.T("images.newest"), Lang.T("models.trending"));
        Button hfSearchButton = MakeButton(Lang.T("images.search"), K.AccentDark);
        hfResults = List();
        hfResults.Margin = new Thickness(0, 8, 0, 0);
        hfTitle = Label("", K.Text, 17, bold: true);
        hfTitle.Margin = new Thickness(0, 10, 0, 0);
        hfChips = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        hfInfo = Label("", K.Dimmed);
        hfLink = new HyperlinkButton { Padding = new Thickness(0), IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };
        var hfRepo = new StackPanel();
        hfRepo.Children.Add(hfTitle);
        hfRepo.Children.Add(hfChips);
        hfRepo.Children.Add(hfInfo);
        hfRepo.Children.Add(hfLink);
        hfVariants = List();
        hfVariants.Margin = new Thickness(0, 6, 0, 0);
        hfMmproj = Dropdown(300);
        hfPlacement = Dropdown(180, HfGgufPlaces);
        hfContext = Dropdown(90);
        foreach (int k in ContextSteps.Where(k => k <= 256)) hfContext.Items.Add(k + "k");
        hfContext.SelectedItem = "32k";
        hfProgress = new ProgressBar { Minimum = 0, Maximum = 1000, Height = 10, MinHeight = 10, IsVisible = false, Margin = new Thickness(0, 10, 0, 0) };
        hfStatus = Label("", K.Dimmed);
        hfStatus.Margin = new Thickness(0, 6, 0, 0);
        hfLoad = MakeButton(Lang.T("models.downloadAdd2"), K.AccentDark);
        hfCancel = MakeButton(Lang.T("models.cancel"));
        hfLoad.IsEnabled = false;
        var hfButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        hfButtons.Children.Add(hfLoad);
        hfButtons.Children.Add(hfCancel);
        TextBlock Small(string t, double leftMargin = 0)
        {
            TextBlock l = Label(t, K.Dimmed);
            l.VerticalAlignment = VerticalAlignment.Center;
            l.Margin = new Thickness(leftMargin, 0, 8, 0);
            return l;
        }
        var hfSettings = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        foreach (Control c in new Control[] { Small(Lang.T("models.imageUnderstanding")), hfMmproj, Small(Lang.T("models.runsOn"), 12), hfPlacement, Small(Lang.T("models.context"), 12), hfContext })
            hfSettings.Children.Add(c);
        hfSettingsLine = hfSettings;
        hfVariantsHint = Small(Lang.T("models.smallerLessMemoryA"), 10);
        var variantsHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        hfVariantsTitle = SectionLabel(Lang.T("models.variantQuantization"));
        variantsHeader.Children.Add(hfVariantsTitle);
        variantsHeader.Children.Add(hfVariantsHint);
        var searchLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        searchLine.Children.Add(hfSearch);
        searchLine.Children.Add(hfSort);
        searchLine.Children.Add(hfSearchButton);
        hfOnlyImage = new CheckBox { Content = Lang.T("models.image"), VerticalAlignment = VerticalAlignment.Center };
        hfOnlyVideo = new CheckBox { Content = Lang.T("models.video"), VerticalAlignment = VerticalAlignment.Center };
        hfOnlyAudio = new CheckBox { Content = Lang.T("models.audio"), VerticalAlignment = VerticalAlignment.Center };
        hfOnlyImage.IsCheckedChanged += async (_, _) => await HfSearchAsync();
        hfOnlyVideo.IsCheckedChanged += async (_, _) => await HfSearchAsync();
        hfOnlyAudio.IsCheckedChanged += async (_, _) => await HfSearchAsync();
        var filterLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (Control c in new Control[] { Small(Lang.T("models.onlyWith")), hfOnlyImage, hfOnlyVideo, hfOnlyAudio }) filterLine.Children.Add(c);
        hfFilterLine = filterLine;
        var searchArea = new StackPanel();
        searchArea.Children.Add(searchLine);
        searchArea.Children.Add(filterLine);

        hfDescription = Label(Lang.T("models.onlyReposWithGguf"), K.Dimmed);
        hfDescription.Margin = new Thickness(0, 4, 0, 0);
        Control[] hfRows =
        {
            hfHeading = Label(Lang.T("models.addFromHuggingFace"), K.Text, 20, bold: true), hfDescription, searchArea, hfResults, hfRepo,
            variantsHeader, hfVariants, hfSettings, hfProgress, hfStatus, hfButtons,
        };
        for (int i = 0; i < hfRows.Length; i++)
        {
            Grid.SetRow(hfRows[i], i);
            hf.Children.Add(hfRows[i]);
        }

        // ================= Engine fehlt =================
        missingTitle = Label("", K.Text, 20, bold: true);
        missingText = Label();
        missingText.Margin = new Thickness(0, 10, 0, 0);
        missingButton = MakeButton(Lang.T("models.install"), K.AccentDark);
        missingButton.Margin = new Thickness(0, 14, 0, 0);
        missingButton.HorizontalAlignment = HorizontalAlignment.Left;
        missingPanel = new StackPanel { IsVisible = false };
        missingPanel.Children.Add(missingTitle);
        missingPanel.Children.Add(missingText);
        missingPanel.Children.Add(missingButton);
        missingButton.Click += async (_, _) => await InstallEngineAsync();

        right.Children.Add(detail);
        right.Children.Add(hf);
        right.Children.Add(missingPanel);
        var root = new DockPanel();
        DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(left);
        root.Children.Add(right);
        Content = root;

        // ---------------- Ereignisse
        list.SelectionChanged += (_, _) => _ = SelectionChangedAsync();
        leftA.Click += async (_, _) => await LeftAAsync();
        leftB.Click += async (_, _) => await LeftBAsync();

        foreach (TextBox t in new[] { name, additional }) t.OnText(() => FormChanged());
        foreach (ComboBox c in new[] { cacheType, flash, mmproj }) c.SelectionChanged += (_, _) => FormChanged();
        context.PropertyChanged += (_, e) => { if (e.Property == ComboBox.TextProperty) FormChanged(); };
        foreach (NumericUpDown n in new[] { layers, cpuMoe, threads, ttl }) n.ValueChanged += (_, _) => FormChanged();
        save.Click += async (_, _) => await SaveAsync();
        discard.Click += (_, _) => { if (current != null) Display(current); };
        measure.Click += async (_, _) => await TestAsync();
        remove.Click += async (_, _) => await RemoveAsync();
        alias.Click += async (_, _) => await CreateAliasAsync();
        tune.Click += async (_, _) => await TuneAsync();
        fit.Click += (_, _) => Fit();
        mmprojLoad.Click += async (_, _) => await LoadMmprojLaterAsync();
        loraFind.Click += async (_, _) => await FindLoraAsync();
        lora.SelectionChanged += (_, _) => FormChanged();
        loraStrength.ValueChanged += (_, _) => FormChanged();
        sourceLink.Click += (_, _) => { if (sourceLink.Tag is string u) Open(u); };

        hfSearchButton.Click += async (_, _) => await HfSearchAsync();
        hfSearch.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await HfSearchAsync(); } };
        hfResults.SelectionChanged += async (_, _) =>
        {
            if (Selected(hfResults) is not HfModel m) return;
            if (hfBasalt) await ShowBasaltRepoAsync(m); else if (hfExl) await ShowHfExlRepoAsync(m); else await ShowHfRepoAsync(m);
        };
        hfResults.SelectionChanged += (_, _) =>
        {
            if (Selected(hfResults) is FlmFamily f) ShowFlmFamily(f);
        };
        hfVariants.SelectionChanged += (_, _) => CheckHfButton();
        foreach (ComboBox c in new[] { hfPlacement, hfContext, hfMmproj }) c.SelectionChanged += (_, _) => Redraw(hfVariants);
        hfVariants.SelectionChanged += (_, _) => HfVariantChanged();
        hfPlacement.SelectionChanged += (_, _) => HfVariantChanged();
        hfContext.SelectionChanged += (_, _) => { if (hfBasalt) BasaltVariantChanged(); };
        hfLoad.Click += async (_, _) => await HfDownloadAsync();
        hfCancel.Click += (_, _) => { if (download != null) download.Cancel(); else if (current != null) Display(current); };
        hfLink.Click += (_, _) => { if (hfLink.Tag is string u) Open(u); };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control) && detail.IsVisible && save.IsEnabled)
            {
                e.Handled = true;
                _ = SaveAsync();
            }
        };
        clock.Tick += async (_, _) => await LiveAsync();
        Opened += async (_, _) =>
        {
            SwitchTabLook();
            await LiveAsync();
            await LoadListAsync();
            if (!closed) clock.Start();
        };
    }

    // ================================================================== Aufbau-Helfer

    /// <summary>"…-IQ3_XXS-mtp.gguf" → "IQ3_XXS" (zuverlässiger als general.file_type, das manche Spezial-Quants falsch setzen).</summary>
    private static string? QuantFromName(string file) =>
        Regex.Match(Path.GetFileNameWithoutExtension(file), @"(?i)(?<![A-Za-z0-9])(UD-)?(I?Q\d_[A-Z0-9_]+?|I?Q\d_\d|BF16|F16|F32|MXFP4)(?=$|[-.]|_(?!K|S|M|L|X|NL|0|1))") is { Success: true } m
            ? m.Value.ToUpperInvariant() : null;

    private static int Ngl(LlamaSettings e) => e.Placement switch { Placement.Gpu => 999, Placement.Mixed => e.GpuLayers, _ => 0 };

    /// <summary>Betriebsart im Umschalter: 0 = nur VRAM, 1 = RAM + VRAM (Experten im RAM oder Schichten geteilt), 2 = nur CPU.</summary>
    private static int ModeOf(LlamaSettings e) => e.Placement switch
    {
        Placement.Cpu => 2,
        Placement.Gpu when e.CpuMoe == 0 => 0,
        _ => 1,
    };

    /// <summary>Betriebsart gewählt: Felder auf die ideale Aufteilung dafür setzen (bei gleichem Kontext und KV-Cache).</summary>
    private void ModeChosen(int mode)
    {
        if (edited == null) return;
        placement.Selected = mode;
        if (CurrentInfo is GgufInfo info)
        {
            (double _, double ramTotal) = SystemInfo.Ram();
            LlamaSettings ideal = LlamaModels.Check(edited, info, edited.ExtraSize, Budget, LlamaModels.RamBudget(ramTotal))[mode].Ideal;
            filling = true;
            try
            {
                layers.Value = Math.Clamp(ideal.Placement == Placement.Mixed ? ideal.GpuLayers : layerCount > 0 ? layerCount : 99, 0, Max(layers));
                cpuMoe.Value = Math.Clamp(ideal.CpuMoe, 0, Max(cpuMoe));
            }
            finally { filling = false; }
        }
        FormChanged();
    }

    // ================================================================== Live: Grafikkarte, geladene Modelle

    private async Task LiveAsync()
    {
        GpuInfo? g = await SystemInfo.GpuAsync();
        if (closed) return;
        bool newTotal = gpu?.VramTotalMb != g?.VramTotalMb;
        gpu = g;
        // Kurz in der Karte „Speicherbedarf“, ausführlich im Tooltip
        gpuText.Text = g == null
            ? (SystemInfo.NvidiaMissing ? Lang.T("images.noNvidiaCard") : "")
            : $"{Regex.Replace(g.Name, @"^(NVIDIA\s+)?(GeForce\s+)?", "")} · {g.VramUsedMb / 1024.0:0.0}/{g.VramTotalMb / 1024.0:0.0} GB · {g.Last} %";
        Tip(gpuText, g == null
            ? (SystemInfo.NvidiaMissing ? Lang.T("models.noNvidiaGraphicsCard") : "")
            : Lang.T("models.0Nvram10", g.Name, g.VramUsedMb / 1024.0, g.VramTotalMb / 1024.0, g.Last));

        List<RunningModel>? run = await swap.CurrentAsync();
        if (closed) return;
        var updated = (run ?? new()).Where(m => m.Ready || m.Switching).Select(m => m.Id).ToHashSet();
        if (!updated.SetEquals(loaded) || newTotal)
        {
            loaded = updated;
            Redraw(list);
            Redraw(hfVariants);
            if (current is ModelItem mp && detail.IsVisible) { ShowRunning(mp); ShowEstimate(); }
        }
    }

    private void ShowRunning(ModelItem p) =>
        runningText.Text = loaded.Contains(p.Model.Id) ? Lang.T("models.loadedRightNow") : "";

    // ================================================================== Liste

    private async Task LoadListAsync(string? selectedId = null, string? selectedFile = null)
    {
        if (selectedId == null && selectedFile == null)
        {
            if (current is ModelItem old) selectedId = old.Model.Id;
            else if (current is FileItem d) selectedFile = d.FileName;
            else if (current is ExlFolderItem x) selectedFile = x.Folder;
            else if (current is FlmTagItem t) selectedFile = t.Tag;
            else if (current is BasaltFileItem bf) selectedFile = bf.File;
        }
        List<Item> found;
        tests = ModelTests.All();
        Engine tab = engine;
        if (tab == Engine.Flm && Flm.Present() && Flm.Catalog == null)
        {
            detailStatus.Text = Lang.T("models.readingTheFastflowlmModels");
            try { await Flm.ReadCatalogAsync(); } catch (Exception ex) { detailStatus.Text = "FastFlowLM: " + ex.Message; }
        }
        if (tab == Engine.Basalt && Basalt.Catalog == null)
        {
            try { await Basalt.ReadCatalogAsync(); } catch (Exception ex) { detailStatus.Text = "Basalt: " + ex.Message; }
        }
        try { found = await Task.Run(() => Collect(tab)); }
        catch (Exception ex) { detailStatus.Text = Lang.T("models.configYamlNotReadable") + ex.Message; return; }
        if (closed || tab != engine) return;   // inzwischen anderer Reiter

        switchingSelection = true;
        entries = found;
        list.Items.Clear();
        ResetScroll(list);
        foreach (Item p in found)
        {
            Item item = p;
            list.Items.Add(Row(item, item is Header ? 34 : 50, (g, r) => DrawList(g, r, item), item is not Header));
        }
        int index = found.FindIndex(p => p is ModelItem m && m.Model.Id == selectedId || p is FileItem d && d.FileName == selectedFile
                                         || p is ExlFolderItem x && x.Folder == selectedFile || p is FlmTagItem t && t.Tag == selectedFile
                                         || p is BasaltFileItem bf && bf.File == selectedFile);
        bool missing = EngineMissing(tab);
        if (index < 0 && !missing) index = found.FindIndex(p => p is not Header);
        list.SelectedIndex = -1;
        switchingSelection = false;
        lastSelection = -1;
        if (index >= 0)
        {
            list.SelectedIndex = index;   // löst Anzeigen aus
            list.ScrollIntoView(index);
        }
        else
        {
            current = null;
            ShowEmpty();
        }
    }

    private static List<Item> Collect(Engine tab)
    {
        var gpuList = new List<ModelItem>();
        var cpuList = new List<ModelItem>();
        var others = new List<ModelItem>();
        foreach (ConfigFile.Model m in ConfigFile.Models().Where(m => m.Id != "comfyui_auto"))   // ComfyUI braucht der Bild-MCP
        {
            bool mine = tab switch
            {
                Engine.Llama => m.Kind == "llama.cpp" || m.Kind == Lang.T("models.kindOther"),
                Engine.Strata => m.Kind == "Strata",
                Engine.Flm => m.Kind == "FastFlowLM",
                Engine.Basalt => m.Kind == Basalt.Kind,
                _ => m.Kind == "exllamav3",
            };
            if (!mine) continue;
            var p = new ModelItem { Model = m, Group = ConfigFile.GroupOf(m.Id), Block = ConfigFile.Block(m.Id) };
            if (p.Block != null) p.AliasOf = ModelBlock.AliasOf(p.Block);
            if (m.Kind == "llama.cpp" && ConfigFile.Block(m.Id) is List<string> block)
            {
                p.Block = block;
                p.E = LlamaSettings.FromBlock(block);
                p.Origin = LlamaSettings.Origin(block);
                string f = p.E.ModelFile;
                p.FileMissing = !File.Exists(f);
                if (!p.FileMissing) p.Info = Gguf.Read(f);
                if (p.E.MmprojFile is string mm)
                {
                    p.MmprojMissing = !File.Exists(mm);
                    if (!p.MmprojMissing) { p.MmprojInfo = Gguf.Read(mm); }
                }
                (p.E.Placement == Placement.Cpu ? cpuList : gpuList).Add(p);
            }
            else if (m.Kind == "exllamav3" && ConfigFile.Block(m.Id) is List<string> xblock)
            {
                p.Block = xblock;
                p.X = ExlSettings.FromBlock(xblock);
                p.Origin = LlamaSettings.Origin(xblock);
                p.FileMissing = !File.Exists(Path.Combine(p.X.FolderPath, "config.json"));
                if (!p.FileMissing) { p.XConfig = ExLlama.ReadConfig(p.X.FolderPath); p.XWeights = ExLlama.WeightBytes(p.X.FolderPath); }
                gpuList.Add(p);
            }
            else if (m.Kind == "FastFlowLM" && p.Block != null)
            {
                p.FlmTag = Flm.TagOf(string.Join("\n", p.Block));
                p.F = Flm.Find(p.FlmTag);
                // Modell in FastFlowLM nicht (mehr) geladen?
                p.FileMissing = Flm.Installed != null && p.FlmTag != null && !Flm.Installed.Contains(p.FlmTag, StringComparer.OrdinalIgnoreCase);
                others.Add(p);
            }
            else if (m.Kind == Basalt.Kind && p.Block != null)
            {
                p.BasaltFile = Basalt.FileOf(string.Join("\n", p.Block));
                p.B = Basalt.FamilyOf(p.BasaltFile);
                p.FileMissing = p.BasaltFile == null || !File.Exists(Basalt.Full(p.BasaltFile));
                gpuList.Add(p);
            }
            else others.Add(p);
        }

        var result = new List<Item>();
        void Group(string title, IEnumerable<Item> entryList)
        {
            var l = entryList.ToList();
            if (l.Count == 0) return;
            result.Add(new Header { Text = title });
            result.AddRange(l);
        }
        switch (tab)
        {
            case Engine.Llama:
                var files = LlamaModels.Unused().Select(f =>
                {
                    string path = LlamaModels.Full(f);
                    GgufInfo? info = Gguf.Read(path);
                    return new FileItem { FileName = f, Info = info, Size = info?.Total ?? new FileInfo(path).Length };
                }).ToList();
                Group(Lang.T("models.groupGpu"), WithAliases(gpuList));
                Group(Lang.T("models.groupCpu"), WithAliases(cpuList));
                Group(Lang.T("models.groupOther"), WithAliases(others));
                Group(Lang.T("models.notAddedDataModels3"), files);
                break;
            case Engine.Strata:
                Group("STRATA-PRESETS", WithAliases(others));
                break;
            case Engine.Flm:
                var used = others.Select(o => o.FlmTag).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                var tags = (Flm.Installed ?? new()).Where(t => !used.Contains(t))
                    .Select(t => new FlmTagItem { Tag = t, Info = Flm.Find(t) }).ToList();
                Group("NPU (FASTFLOWLM)", WithAliases(others));
                Group(Lang.T("models.loadedNotAdded"), tags);
                break;
            case Engine.Basalt:
                var packs = Basalt.Unused().Select(f => new BasaltFileItem
                {
                    File = f, Size = Basalt.SizeOf(f), Family = Basalt.FamilyOf(f),
                }).ToList();
                Group(Lang.T("models.groupGpu"), WithAliases(gpuList));
                Group(Lang.T("basalt.groupNotAdded"), packs);
                break;
            default:
                var folders = ExLlama.Unused().Select(f =>
                {
                    string path = Path.Combine(Paths.Exl3Models, f);
                    return new ExlFolderItem { Folder = f, Config = ExLlama.ReadConfig(path), Weights = ExLlama.WeightBytes(path) };
                }).ToList();
                Group(Lang.T("models.groupGpu"), WithAliases(gpuList));
                Group(Lang.T("models.notAddedDataModels4"), folders);
                break;
        }
        return result;
    }

    private void DrawList(DrawingContext g, Rect r, Item item)
    {
        if (item is Header k)
        {
            Draw.Text(g, k.Text, new Rect(10, 12, r.Width - 20, 20), K.Accent, Draw.Small);
            return;
        }
        double x = 14;
        string line1, line2, rightText = "";
        string rightColor = K.Dimmed;
        string? entry = null;
        if (item is ModelItem p)
        {
            line1 = ModelBlock.WithoutPrefix(p.Name);   // die Engine zeigt der Reiter
            if (p.AliasOf != null) x += 16;   // Alias: eingerückt unter seinem Modell
            if (p.IsLlama)
            {
                var parts = new List<string> { p.E!.Short };
                if (p.Info != null) parts.Add(Gb(p.Info.Total));
                if (p.E.MmprojPath != null && !p.MmprojMissing) parts.Add(Lang.T("models.image"));
                if (p.E.VideoMeta && p.E.MmprojPath != null && !p.MmprojMissing) parts.Add(Lang.T("models.video"));
                if (p.E.AudioMeta && p.E.MmprojPath != null && !p.MmprojMissing) parts.Add(Lang.T("models.audio"));
                if (p.FileMissing) parts.Add(Lang.T("models.fileMissing"));
                line2 = string.Join(" · ", parts);
                if (p.E.Placement == Placement.Cpu)
                    rightText = TestFor(p.Model.Id, ModeLabels[2], CmdKey(p.E)) is { } tc ? $"RAM · {tc.GenTps:0.0} t/s" : "RAM";
                else if (TestFor(p.Model.Id, ModeLabels[ModeOf(p.E)], CmdKey(p.E)) is { } tr)
                { rightText = $"{tr.VramGb:0.0} GB · {tr.GenTps:0} t/s"; rightColor = K.Text; }
                else if (p.Info != null && p.E.Placement != Placement.Cpu)
                {
                    Estimate s = EstimateUsage(p.Info, p.E, p.E.ExtraSize);
                    rightText = "≈ " + Gb(s.Gpu);
                    rightColor = Rating(s.Gpu).Color;
                }
                else if (p.Info != null) rightText = "RAM";
            }
            else if (p.IsExl)
            {
                var parts = new List<string> { p.X!.Short };
                if (p.XWeights > 0) parts.Add(Gb(p.XWeights));
                if (p.X.Vision) parts.Add(Lang.T("models.image"));
                if (p.FileMissing) parts.Add(Lang.T("models.folderMissing"));
                line2 = string.Join(" · ", parts);
                if (TestFor(p.Model.Id, Lang.T("models.vramOnly"), ExlKey(p.X)) is { } tr)
                { rightText = $"{tr.VramGb:0.0} GB · {tr.GenTps:0} t/s"; rightColor = K.Text; }
                else if (!p.FileMissing)
                {
                    Estimate s = ExLlama.Calculate(p.XWeights, p.XConfig, p.X.Context, p.X.CacheMode);
                    rightText = "≈ " + Gb(s.Gpu);
                    rightColor = Rating(s.Gpu).Color;
                }
            }
            else if (p.IsFlm)
            {
                var parts = new List<string> { p.FlmTag ?? "?" };
                if (p.F?.Bytes > 0) parts.Add(Gb(p.F.Bytes));
                if (p.F?.Vision == true) parts.Add(Lang.T("models.image"));
                if (p.FileMissing) parts.Add(Lang.T("models.notLoaded"));
                line2 = string.Join(" · ", parts);
                if (p.Block != null && TestFor(p.Model.Id, Flm.Device(p.FlmTag), LlamaSettings.CmdText(p.Block)) is { } tf2)
                { rightText = $"{tf2.GenTps:0.0} t/s"; rightColor = K.Text; }
                else rightText = Flm.Device(p.FlmTag);
            }
            else if (p.IsBasalt)
            {
                var parts = new List<string> { p.BasaltFile is string bfile ? Path.GetFileNameWithoutExtension(bfile) : "?" };
                if (p.B?.Vision == true && p.Block != null && ModelBlock.ReadVision(p.Block)) parts.Add(Lang.T("models.image"));
                if (p.FileMissing) parts.Add(Lang.T("models.fileMissing"));
                line2 = string.Join(" · ", parts);
                if (p.Block != null && TestFor(p.Model.Id, "Basalt", LlamaSettings.CmdText(p.Block)) is { } tb)
                { rightText = $"{tb.VramGb:0.0} GB · {tb.GenTps:0} t/s"; rightColor = K.Text; }
            }
            else
            {
                line2 = p.Model.Kind + (p.Model.StrataPreset != null ? $" · Preset {p.Model.StrataPreset}" : "");
                if (p.Block != null && TestFor(p.Model.Id, "Strata", LlamaSettings.CmdText(p.Block)) is { } ts)
                { rightText = $"{ts.VramGb:0.0} GB · {ts.GenTps:0} t/s"; rightColor = K.Text; }
            }
            if (p.AliasOf != null) line2 = "Alias · " + line2;
            if (loaded.Contains(p.Model.Id)) entry = K.Green;
            if (p.FileMissing || p.MmprojMissing || (p.E != null && p.E.VisionMeta && p.E.MmprojPath == null)) entry = K.Red;
        }
        else if (item is BasaltFileItem bi)
        {
            line1 = Path.GetFileNameWithoutExtension(bi.File);
            line2 = Gb(bi.Size) + Lang.T("models.notAddedYet");
        }
        else if (item is FlmTagItem ft)
        {
            line1 = ft.Tag;
            line2 = (ft.Info?.Bytes > 0 ? Gb(ft.Info.Bytes) + " · " : "") + Lang.T("models.loadedNotAddedYet");
        }
        else if (item is ExlFolderItem ef)
        {
            line1 = ef.Folder;
            line2 = Gb(ef.Weights) + (ef.Config?.Bpw is double bpw ? $" · {bpw:0.##} bpw" : "") + Lang.T("models.notAddedYet");
        }
        else
        {
            var d = (FileItem)item;
            line1 = LlamaModels.SuggestId(d.FileName);
            line2 = $"{Gb(d.Size)}" + (d.Info?.ParameterText is string pt ? $" · {pt}" : "") + ((QuantFromName(d.FileName) ?? d.Info?.Quantization) is { Length: > 0 } q ? $" · {q}" : "") + Lang.T("models.notAddedYet");
        }
        if (entry != null) g.DrawEllipse(Ui.Brush(entry), null, new Point(7, 14), 3, 3);
        double rightWidth = rightText.Length > 0 ? Draw.Width(rightText, Draw.Small) + 10 : 0;
        Draw.Text(g, line1, new Rect(x, 6, r.Width - x - rightWidth - 6, 22), K.Text, bold: true);
        Draw.Text(g, line2, new Rect(x, 27, r.Width - x - 10, 20), K.Dimmed, Draw.Small);
        if (rightText.Length > 0)
            Draw.Text(g, rightText, new Rect(r.Width - rightWidth - 6, 8, rightWidth, 20), rightColor, Draw.Small, right: true);
    }

    private async Task SelectionChangedAsync()
    {
        if (switchingSelection) return;
        int i = list.SelectedIndex;
        if (i < 0 || i >= entries.Count) return;
        if (entries[i] is Header)
        {
            SetSelection(lastSelection >= 0 && lastSelection < entries.Count ? lastSelection : -1);
            return;
        }
        if (changed && detail.IsVisible && i != lastSelection)
        {
            SetSelection(lastSelection);   // erst zurück, nach „Ja“ wieder hin
            if (!await YesNo(Lang.T("images.theChangesAreNot"))) return;
            changed = false;
            SetSelection(i);
        }
        lastSelection = i;
        Display(entries[i]);
    }

    /// <summary>Auswahl der Liste setzen, ohne Anzeigen auszulösen.</summary>
    private void SetSelection(int i)
    {
        switchingSelection = true;
        list.SelectedIndex = i;
        switchingSelection = false;
    }

    // ================================================================== Detail anzeigen

    private void Display(Item p)
    {
        current = p;
        hf.IsVisible = missingPanel.IsVisible = false;
        detail.IsVisible = true;
        filling = true;
        try
        {
            detailStatus.Text = "";
            detailStatus.Fg(K.Dimmed);
            ClearChips();
            sourceLink.IsVisible = false;
            hfRow.Text = "";
            hfRow.IsVisible = false;
            mmprojLoad.IsVisible = false;
            otherText.IsVisible = false;
            sEdited = null;
            paramsAvailable = false;
            alias.IsVisible = p is ModelItem { Model.Kind: "llama.cpp" or "Strata" or "exllamav3" or "FastFlowLM" or "Basalt" };
            alias.IsEnabled = true;
            ResetFlmRows();

            if (p is BasaltFileItem || p is ModelItem { IsBasalt: true })
            {
                DisplayBasalt(p);
                return;
            }

            if (p is FlmTagItem || p is ModelItem { IsFlm: true })
            {
                DisplayFlm(p);
                return;
            }

            if (p is ExlFolderItem || p is ModelItem { IsExl: true })
            {
                DisplayExl(p);
                return;
            }
            if (p is ModelItem m && !m.IsLlama)
            {
                edited = null;
                title.Text = ModelBlock.WithoutPrefix(m.Name);
                subtitle.Text = $"{m.Model.Id}  ·  {m.Model.Kind}" + (m.Group != null ? Lang.T("models.group", m.Group) : "");
                ShowRunning(m);
                bool image = ConfigFile.Block(m.Model.Id)?.Any(z => Regex.IsMatch(z, @"^      vision:\s*true")) ?? false;
                AddChip(Chip("Text", K.Text));
                AddChip(image ? Chip(Lang.T("models.image2"), K.Green, Lang.T("models.markedAsImageCapable")) : Chip(Lang.T("models.noImage"), K.Dimmed));
                bool strata = m.Model.Kind == "Strata";
                Warn(strata
                    ? Lang.T("models.strataSetsPlacementAnd") +
                      Lang.T("models.removingAlsoDeletesThe3")
                    : Lang.T("models.thisModelIsNot"), K.Dimmed);
                activeForm = infoArea;
                ShowIdentity(2);
                sName.IsReadOnly = !strata;
                if (!strata) sName.Text = m.Name;
                otherText.Text = Lang.T("models.thereAreNoSettings");
                otherText.IsVisible = !strata;
                // Speicherbedarf: Strata verwaltet Platzierung und Speicher selbst
                bar.IsVisible = fit.IsVisible = false;
                Canvas.SetTop(vramText, 44);
                vramText.Text = strata
                    ? Lang.T("models.strataManagesMemoryAnd")
                    : Lang.T("models.noEstimateForThis");
                measure.IsVisible = strata;
                save.IsVisible = discard.IsVisible = strata;
                save.Content = Lang.T("images.save");
                save.IsEnabled = discard.IsEnabled = false;
                infoId.Text = m.Model.Id;
                foreach (Control c in strataRows) c.IsVisible = strata;
                if (strata) FillStrata(m);
                ShowStrataInfo(m, strata);
                remove.Content = Lang.T("images.remove");
                changed = false;
                ApplyTab();
                ShowTests();
                return;
            }

            activeForm = settingsArea;
            ShowIdentity(0);
            bar.IsVisible = true;
            Canvas.SetTop(vramText, 190);
            save.IsVisible = discard.IsVisible = true;
            tune.IsVisible = false;
            GgufInfo? info;
            string? origin = null;
            if (p is ModelItem mp)
            {
                edited = mp.E!.Copy();
                info = mp.Info;
                origin = mp.Origin;
                title.Text = ModelBlock.WithoutPrefix(mp.Name);
                idField.Text = mp.Model.Id;
                string file = Path.GetFileName(mp.E.ModelFile);
                subtitle.Text = $"{mp.Model.Id}  ·  {file}" + (info != null ? $"  ·  {Gb(info.Total)}" : "");
                ShowRunning(mp);
                save.Content = Lang.T("images.save");
                measure.IsVisible = true;
                remove.Content = Lang.T("images.remove");
            }
            else
            {
                var d = (FileItem)p;
                info = d.Info;
                string? matching = LlamaModels.MatchingMmproj(d.FileName);
                edited = LlamaModels.Defaults(d.FileName, matching, true, 32768);
                if (info?.ContextTrained is > 0 and < 32768) edited.Context = info.ContextTrained;
                if (info != null && Budget > 0) Fit(edited, info, edited.ExtraSize);
                title.Text = ModelBlock.WithoutPrefix(edited.Name);
                idField.Text = Lang.T("models.assignedWhenAdding") + ConfigFile.FreeId(LlamaModels.SuggestId(d.FileName), ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig))) + ")";
                subtitle.Text = Lang.T("models.01NotIn", d.FileName, Gb(d.Size));
                runningText.Text = "";
                save.Content = Lang.T("models.add");
                measure.IsVisible = false;
                remove.Content = Lang.T("models.deleteFile");
            }

            ShowCapabilities(info, edited, origin);
            FillForm(edited, info);
            FillParams(edited.Params, info?.Sampling.Count > 0 || origin != null);
            changed = p is FileItem;
            save.IsEnabled = changed;
            discard.IsEnabled = false;
            if (origin != null) _ = LoadHfRowAsync(origin, p);
        }
        finally { filling = false; }
        ApplyTab();
        ShowEstimate();
        ShowTests();
        CheckWarnings();
    }

    /// <summary>Angaben eines Strata-Presets (aus „strata launch --list-presets“) als Chips und Tabelle; liest die Presets bei Bedarf.</summary>
    private void ShowStrataInfo(ModelItem m, bool strata)
    {
        infoTable.Children.Clear();
        infoTable.RowDefinitions.Clear();
        infoSection.IsVisible = infoTable.IsVisible = strata;
        tune.IsVisible = strata && m.Model.StrataPreset != null && Setup.StrataPresent();
        if (!strata) return;
        StrataPreset? p = Strata.Find(m.Model.StrataPreset);
        if (p == null)
        {
            if (Strata.Presets == null && Setup.StrataPresent())
            {
                InfoRow("Preset", (m.Model.StrataPreset ?? "–") + Lang.T("models.readingDetails"));
                _ = ReloadStrataAsync(m);
            }
            else InfoRow("Preset", (m.Model.StrataPreset ?? "–") + (Setup.StrataPresent() ? Lang.T("models.notFoundInStrata") : Lang.T("models.strataIsNotInstalled")));
            return;
        }
        string Or(string? v, string? fallback = null) => string.IsNullOrWhiteSpace(v) ? fallback ?? Lang.T("models.strataDefault") : v;
        string vision = p.Images switch { null or "" or "off" => Lang.T("status.off"), "cpu" => Lang.T("models.yesEncoderOnThe"), "gpu" => Lang.T("models.yesEncoderOnThe2"), var v => Lang.T("models.yes") + v + ")" };
        if (p.Context is int k) AddChip(Chip(Lang.T("models.contextK", k / 1024), K.Dimmed));
        if (!string.IsNullOrWhiteSpace(p.Drafting)) AddChip(Chip("Drafting " + p.Drafting, K.Blue, Lang.T("models.speculativeDecodingASmall")));
        AddChip(p.TunedPreset != null
            ? Chip(Lang.T("models.optimizedCheck"), K.Green, Lang.T("models.strataHasSearchedThe"))
            : Chip(Lang.T("models.notOptimized"), K.Yellow, Lang.T("models.withOptimizeStrataSearches")));
        InfoRow("Preset", p.Name);
        InfoRow(Lang.T("models.family"), Or(p.Family, "–"));
        InfoRow(Lang.T("images.model"), Or(p.Model, "–"));
        InfoRow(Lang.T("models.contextTokens"), p.Context is int c ? $"{c:N0} ({c / 1024}k)" : Lang.T("models.strataDefault"));
        InfoRow(Lang.T("models.imageUnderstanding"), vision);
        InfoRow("Drafting", Or(p.Drafting));
        InfoRow("KV-Cache", Or(p.KvCache));
        InfoRow("Port (Strata)", p.Port?.ToString() ?? Lang.T("models.strataDefault"));
        InfoRow(Lang.T("models.optimized"), p.TunedPreset != null ? Lang.T("models.yes2") + (p.TunedAt != null ? Lang.T("models.on") + Date(p.TunedAt) : "") : Lang.T("models.no"));
        InfoRow(Lang.T("models.lastUsed"), p.LastUsed != null ? Date(p.LastUsed) : "–");
        InfoRow(Lang.T("models.created"), p.Created != null ? Date(p.Created) : "–");
    }

    private void InfoRow(string label, string value)
    {
        int row = infoTable.RowDefinitions.Count;
        infoTable.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        TextBlock l = Label(label, K.Dimmed);
        l.Margin = new Thickness(0, 3, 14, 3);
        TextBlock v = Label(value);
        v.Margin = new Thickness(0, 3, 0, 3);
        Grid.SetRow(l, row);
        Grid.SetRow(v, row);
        Grid.SetColumn(v, 1);
        infoTable.Children.Add(l);
        infoTable.Children.Add(v);
    }

    /// <summary>„2026-12-05 11:21:21.45“ bzw. „2026-11-29“ → „05.12.2026 11:21“ bzw. „29.11.2026“.</summary>
    private static string Date(string text) =>
        DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime d)
            ? (d.TimeOfDay == TimeSpan.Zero ? d.ToString("dd.MM.yyyy") : d.ToString("dd.MM.yyyy HH:mm"))
            : text;

    private async Task ReloadStrataAsync(ModelItem m)
    {
        await Strata.ReadAsync();
        if (!closed && current == m) Display(m);
    }

    /// <summary>Strata-Preset optimieren (strata tune auto): vorher alle Modelle entladen, läuft im Terminalfenster.</summary>
    private async Task TuneAsync()
    {
        if (current is not ModelItem { Model.StrataPreset: string preset } m) return;
        int answer = await Dialog(Lang.T("models.optimizePreset0N", preset) +
                   Lang.T("models.strataMeasuresTheCurrent") +
                   Lang.T("models.optimizationOfThePreset") +
                   Lang.T("models.allModelsAreUnloaded") +
                   Lang.T("models.doNotCreateImages2"),
                   HintKind.Info, 1, Lang.T("models.cancel"), Lang.T("models.fastApprox20Minutes"), Lang.T("models.thoroughUpTo2"));
        if (answer is not (1 or 2)) return;
        tune.IsEnabled = remove.IsEnabled = false;
        try
        {
            Status(Lang.T("models.unloadingAllModels"), K.Yellow);
            await swap.UnloadAsync();
            Status(Lang.T("models.optimizationRunningInThe2"), K.Yellow);
            await Strata.TuneAsync(preset, answer == 2);
            if (!closed && current == m) Display(m);
            Status(Lang.T("models.optimizationFinishedTheResult2"), K.Green);
        }
        catch (Exception ex) { Status(Lang.T("models.optimize") + ex.Message, K.Red); }
        finally { if (!closed) tune.IsEnabled = remove.IsEnabled = true; }
    }

    private void ShowCapabilities(GgufInfo? info, LlamaSettings e, string? origin)
    {
        ClearChips();
        AddChip(Chip("Text", K.Text));
        GgufInfo? mm = e.MmprojFile is string f && File.Exists(f) ? Gguf.Read(f) : null;
        if (mm?.HasImage == true)
        {
            AddChip(Chip(Lang.T("models.image2"), K.Green, Lang.T("models.mmprojFileWithImage")));
            AddChip(e.VideoMeta ? Chip(Lang.T("models.video2"), K.Green, Lang.T("models.videoTip"))
                              : Chip(Lang.T("models.noVideo"), K.Dimmed, Lang.T("models.noVideoTip")));
        }
        else AddChip(Chip(Lang.T("models.noImage"), K.Dimmed, Lang.T("models.withoutAnMmprojFile")));
        if (mm?.HasAudio == true) AddChip(Chip(Lang.T("models.audio2"), K.Green, Lang.T("models.audioTip")));
        if (info != null)
        {
            if (info.CanUseTools) AddChip(Chip(Lang.T("models.tools"), K.Blue, Lang.T("models.chatTemplateSupportsTool")));
            if (info.CanThink) AddChip(Chip(Lang.T("models.thinking"), K.Blue, Lang.T("models.chatTemplateHasA")));
            if (info.IsMoe) AddChip(Chip(Lang.T("models.moeExperts", info.ExpertsActive, info.Experts), K.Yellow, Lang.T("models.mixtureOfExpertsMany")));
            if (info.ParameterText is string pt) AddChip(Chip(pt + Lang.T("models.parametersSuffix"), K.Text));
            string quant = QuantFromName(e.ModelFile) ?? info.Quantization;
            if (quant.Length > 0) AddChip(Chip(quant, K.Text, Lang.T("models.quantizationFromTheFile")));
            AddChip(Chip(info.Architecture, K.Dimmed, Lang.T("models.architecture")));
            if (info.Layers > 0) AddChip(Chip(Lang.T("models.layersCount", info.Layers), K.Dimmed));
            if (info.ContextTrained > 0) AddChip(Chip(Lang.T("models.maxContext", info.ContextTrained / 1024), K.Dimmed, Lang.T("models.trainedContextLength")));
        }
        if (origin != null)
        {
            sourceLink.Content = NoKeys("Hugging Face: " + origin);
            sourceLink.Tag = "https://huggingface.co/" + origin;
            sourceLink.IsVisible = true;
        }
    }

    private async Task LoadHfRowAsync(string repo, Item purpose)
    {
        try
        {
            if (!hfCache.TryGetValue(repo, out HfModel? m))
            {
                m = await HuggingFace.InfoAsync(repo, CancellationToken.None);
                hfCache[repo] = m;
            }
            if (current != purpose || closed) return;
            hfRow.Text = $"{m.TaskText}" + (m.License != null ? Lang.T("models.license", m.License) : "") + (m.Base != null ? Lang.T("models.base", m.Base) : "") +
                         $"  ·  ↓ {HuggingFace.Number(m.Downloads)}  ·  ♥ {HuggingFace.Number(m.Likes)}";
            hfRow.IsVisible = true;
            LayoutSourceLine();
            if (IsExlCurrent) CheckExlWarnings(); else CheckWarnings();
        }
        catch { }
    }

    private void FillForm(LlamaSettings e, GgufInfo? info)
    {
        name.Text = ModelBlock.WithoutPrefix(e.Name);
        placement.Selected = ModeOf(e);
        int n = info?.Layers ?? 0;
        layers.Maximum = n > 0 ? n : 999;
        layers.Value = Math.Clamp(e.Placement == Placement.Mixed ? e.GpuLayers : n > 0 ? n : 99, 0, Max(layers));
        layerCount = n;
        cpuMoe.Maximum = n > 0 ? n : 999;
        cpuMoe.Value = Math.Clamp(e.CpuMoe, 0, Max(cpuMoe));
        moeShown = info?.IsMoe == true || e.CpuMoe > 0;
        moeLabel.IsVisible = moeHint.IsVisible = moeShown;

        context.Items.Clear();
        int max = info?.ContextTrained > 0 ? info.ContextTrained : int.MaxValue;
        foreach (int k in ContextSteps.Where(k => k * 1024 <= max)) context.Items.Add(k + "k");
        context.Text = e.Context % 1024 == 0 ? e.Context / 1024 + "k" : e.Context.ToString();
        contextHint.Text = info?.ContextTrained > 0 ? Lang.T("models.upTo") + ContextShort(info.ContextTrained) : "";

        // Eigene Kombination (z. B. -ctk q8_0 -ctv q4_0) als vierter Eintrag – bleibt, solange er gewählt ist
        while (cacheType.Items.Count > 3) cacheType.Items.RemoveAt(3);
        int ci = Array.IndexOf(LlamaSettings.CacheTypes, e.CacheK);
        if (e.CacheK != e.CacheV || ci < 0) { cacheType.Items.Add(Lang.T("models.cacheOwn", e.CacheK, e.CacheV)); cacheType.SelectedIndex = 3; }
        else cacheType.SelectedIndex = ci;
        flash.SelectedIndex = e.FlashAttn switch { "on" => 0, "off" => 1, _ => 2 };
        threads.Value = Math.Clamp(e.Threads, 0, 256);
        ttl.Value = Math.Clamp(e.Ttl / 60, 0, 10000);
        additional.Text = string.Join(" ", e.More);

        mmproj.Items.Clear();
        mmproj.Items.Add(Lang.T("models.noneTextOnly"));
        foreach (string f in LlamaModels.MmprojFiles()) mmproj.Items.Add(f);
        // relativ zum Modellordner (mit Unterordner) wie in der Liste; Pfade außerhalb behalten ihren Pfad aus cmd
        string? currentMm = e.MmprojPath != null ? LlamaModels.RelOfCmd(e.MmprojPath) : null;
        mmprojOutside = currentMm != null && !e.MmprojPath!.Trim('"').Replace('\\', '/').StartsWith("${modelle}/", StringComparison.Ordinal)
            ? (currentMm, e.MmprojPath) : null;
        if (currentMm != null && !mmproj.Items.Contains(currentMm)) mmproj.Items.Add(currentMm);
        mmproj.SelectedItem = currentMm ?? Lang.T("models.noneTextOnly");
        FitWidth(mmproj, 300);
        Move(mmprojLoad, GField + mmproj.Width + 8);
        FillLora(e);
        AdjustVisibility();
    }

    private void AdjustVisibility()
    {
        bool hybrid = placement.Selected == 1, cpu = placement.Selected == 2;
        // Nicht einstellbare Werte als Text statt als gesperrtes Feld; einstellbar nur bei RAM + VRAM
        layers.IsVisible = hybrid;
        layersHint.Text = hybrid ? (layerCount > 0 ? Lang.T("models.of0", layerCount) : "")
            : cpu ? Lang.T("models.noneRunsFullyOn")
            : layerCount > 0 ? Lang.T("models.all0", layerCount) : Lang.T("models.all");
        layersHint.Fg(hybrid ? K.Dimmed : K.Text);
        int lx = hybrid ? GField + 72 : GField;
        Move(layersHint, lx, GCol2Label - 8 - lx);
        cpuMoe.IsVisible = hybrid && moeShown;
        moeHint.Text = hybrid ? Lang.T("models.layers") : cpu ? Lang.T("models.notApplicableRunsFully") : Lang.T("models.noneEverythingInVram");
        moeHint.Fg(hybrid ? K.Dimmed : K.Text);
        int mx = hybrid ? GCol2Field + 72 : GCol2Field;
        Move(moeHint, mx, GInner + 14 - mx);
        flash.IsEnabled = true;
    }

    /// <summary>Formular → bearbeitet; dann Schätzung und Warnungen neu.</summary>
    private void FormChanged()
    {
        if (filling || edited == null) return;
        LlamaSettings e = edited;
        e.Name = ModelBlock.WithPrefix("llama.cpp", name.Text ?? "");
        // Betriebsart → Platzierung: RAM + VRAM mit allen Schichten auf der GPU = Gpu mit MoE-Experten im RAM, sonst Gemischt
        int ngl = Val(layers);
        bool allLayers = layerCount > 0 ? ngl >= layerCount : ngl >= 99;
        e.CpuMoe = placement.Selected == 1 ? Val(cpuMoe) : 0;
        e.Placement = placement.Selected switch { 0 => Placement.Gpu, 2 => Placement.Cpu, _ => allLayers ? Placement.Gpu : Placement.Mixed };
        e.GpuLayers = ngl;
        if (ReadContext(context.Text ?? "") is int k) e.Context = k;
        if (cacheType.SelectedIndex is >= 0 and < 3) e.CacheK = e.CacheV = LlamaSettings.CacheTypes[cacheType.SelectedIndex];
        e.FlashAttn = flash.SelectedIndex switch { 0 => "on", 1 => "off", _ => "auto" };
        e.Threads = Val(threads);
        e.Ttl = Val(ttl) * 60;
        e.More = LlamaSettings.Words(additional.Text ?? "");
        e.MmprojPath = mmproj.SelectedIndex <= 0 ? null
            : mmprojOutside is { } outside && Equals(mmproj.SelectedItem, outside.Item) ? outside.Path
            : "${modelle}/" + mmproj.SelectedItem;
        ReadLora(e);
        GgufInfo? mmInfo = e.MmprojFile is string mf && File.Exists(mf) ? Gguf.Read(mf) : null;
        e.VisionMeta = e.MmprojPath != null && (mmInfo == null || mmInfo.HasImage);
        // Video: bei gleicher mmproj wie gespeichert bleibt es; neue mmproj → aus ihrem Projektor geschätzt
        e.VideoMeta = e.VisionMeta && (current is ModelItem { E: { } saved } && saved.MmprojPath == e.MmprojPath
                                       ? saved.VideoMeta : LlamaModels.GuessVideo(e.MmprojFile));
        e.AudioMeta = e.MmprojPath != null && (mmInfo?.HasAudio ?? current is ModelItem { E.AudioMeta: true });
        AdjustVisibility();
        changed = true;
        save.IsEnabled = true;
        discard.IsEnabled = current is ModelItem;
        alias.IsEnabled = false;   // Alias kopiert den gespeicherten Stand
        if (current is ModelItem mp) ShowCapabilities(mp.Info, e, mp.Origin);
        else if (current is FileItem dp) ShowCapabilities(dp.Info, e, null);
        ShowEstimate();
        ShowTests();
        CheckWarnings();
    }

    /// <summary>Kurze Kontextangabe für die Hinweise: 262144 → „256k“, 1048576 → „1M“.</summary>
    private static string ContextShort(int tokens) =>
        tokens >= 1 << 20 && tokens % (1 << 20) == 0 ? $"{tokens >> 20}M" : $"{tokens / 1024}k";

    private static int? ReadContext(string t)
    {
        Match m = Regex.Match(t.Trim().ToLowerInvariant(), @"^(\d+(?:[.,]\d+)?)\s*(k|m)?$");
        if (!m.Success) return null;
        double z = double.Parse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture);
        if (m.Groups[2].Value == "k") z *= 1024;
        if (m.Groups[2].Value == "m") z *= 1024 * 1024;
        int k = (int)z;
        return k is >= 512 and <= 16 << 20 ? k : null;
    }

    private GgufInfo? CurrentInfo => current switch { ModelItem m => m.Info, FileItem d => d.Info, _ => null };

    private static Estimate EstimateUsage(GgufInfo info, LlamaSettings e, long mmproj) =>
        VramEstimate.Calculate(info, e.Context, Ngl(e), e.CpuMoe, e.CacheK, e.CacheV, e.FlashAttn != "off", mmproj, e.Placement == Placement.Cpu)
            with { WithLora = e.LoraPath != null };

    private static string CmdKey(LlamaSettings e) => string.Join(" ", e.CmdLines());

    private (string Text, string Color) Rating(long gpuBytes)
    {
        long budget = Budget;
        if (budget <= 0) return ("", K.Dimmed);
        if (gpuBytes <= budget * 0.92) return (Lang.T("fit.good"), K.Green);
        if (gpuBytes <= budget + Reserve) return (Lang.T("fit.tight"), K.Yellow);   // passt nur, wenn sonst kaum etwas die Grafikkarte nutzt
        return (Lang.T("models.tooLarge"), K.Red);
    }

    private void ShowEstimate()
    {
        if (IsExlCurrent) { ShowExlEstimate(); return; }
        if (IsFlmCurrent) { ShowFlmEstimate(); return; }
        if (IsBasaltCurrent) { ShowBasaltEstimate(); return; }
        if (edited == null) return;
        GgufInfo? info = CurrentInfo;
        LlamaSettings e = edited;
        long total = gpu is { VramTotalMb: > 0 } g ? (long)g.VramTotalMb << 20 : 0;
        var (measVram, measRam) = MeasuredNow();
        (double ramUsed, double ramTotal) = SystemInfo.Ram();
        long ramBytes = (long)(ramTotal * 1073741824), ramFree = (long)((ramTotal - ramUsed) * 1073741824);
        if (info == null)
        {
            bar.Set(null, total, measVram, ramBytes, ramFree, measRam);
            placement.SetChecks(new ModeCheck?[3]);
            vramText.Text = Lang.T("models.ggufHeaderNotReadable");
            fit.IsVisible = false;
            return;
        }
        long mm = e.ExtraSize;
        Estimate s = EstimateUsage(info, e, mm);
        bar.Set(s, total, measVram, ramBytes, ramFree, measRam);
        placement.SetChecks(LlamaModels.Check(e, info, mm, Budget, LlamaModels.RamBudget(ramTotal)));

        var t = new List<string>();
        if (e.Placement != Placement.Cpu)
        {
            (string rating, _) = Rating(s.Gpu);
            t.Add(Lang.T("models.graphicsCard0", Gb(s.Gpu)) + (rating.Length > 0 ? $" – {rating}" : ""));   // Aufteilung zeigt die Legende
        }
        else t.Add(Lang.T("models.runsOnlyOnThe"));
        if (s.Ram > 64L << 20)
            t.Add(Lang.T("models.ram0Free1", Gb(s.Ram), ramTotal - ramUsed) +
                  (s.Ram > LlamaModels.RamBudget(ramTotal) ? Lang.T("models.tooLittleRam2") : ""));

        long budget = Budget;
        if (budget > 0 && e.Placement != Placement.Cpu)
        {
            int maxK = VramEstimate.MaxContext(info, budget, Ngl(e), e.CpuMoe, e.CacheK, e.CacheV, e.FlashAttn != "off", mm);
            if (maxK == 0) t.Add(Lang.T("models.doesNotFitLike"));
            else t.Add(Lang.T("models.contextFitsUpTo", maxK / 1024) + (info.ContextTrained > 0 && maxK >= info.ContextTrained ? Lang.T("models.maximumOfTheModel") : ""));
        }
        vramText.Text = string.Join("\n", t);
        fit.IsVisible = budget > 0 && e.Placement != Placement.Cpu && s.Gpu > budget;
    }

    private void CheckWarnings()
    {
        if (edited == null) return;
        LlamaSettings e = edited;
        var w = new List<string>();
        string color = K.Yellow;
        mmprojLoad.IsVisible = false;
        if (current is ModelItem { FileMissing: true }) { w.Add(Lang.T("models.theModelFileIs", e.ModelFile)); color = K.Red; }
        if (e.MmprojFile is string mf && !File.Exists(mf)) { w.Add(Lang.T("models.theMmprojFileIs", Path.GetFileName(mf))); color = K.Red; }
        if (LoraWarning(e) is string loraText) { w.Add(loraText); color = K.Red; }
        if (current is ModelItem mp && mp.E != null && mp.E.VisionMeta && mp.E.MmprojPath == null && !changed)
        {
            w.Add(Lang.T("models.markedAsImageCapable2"));
            color = K.Red;
            save.IsEnabled = true;
        }
        if (current is ModelItem mp3 && mp3.E != null && mp3.E.MmprojPath != null && !mp3.E.VisionMeta && !changed
            && !LlamaModels.AudioOnly(mp3.E.MmprojFile))
        {
            w.Add(Lang.T("models.hasAnMmprojFile"));
            save.IsEnabled = true;
        }
        string? repo = current is ModelItem m2 ? m2.Origin : null;
        if (e.MmprojPath == null && repo != null && hfCache.TryGetValue(repo, out HfModel? hm) && hm.Image)
        {
            w.Add(Lang.T("models.accordingToHuggingFace"));
            mmprojLoad.IsVisible = true;
        }
        if (e.MmprojPath != null && e.MmprojFile is string mf2 && File.Exists(mf2) && Gguf.Read(mf2) is { HasImage: false } mmi)
            w.Add(mmi.HasAudio ? Lang.T("models.theChosenMmprojFile") : Lang.T("models.theChosenMmprojFile2"));
        if (e.MmprojPath != null && e.MmprojFile is string mf3 && CurrentInfo is GgufInfo inf && Gguf.Read(mf3) is GgufInfo mmInf
            && mmInf.Name is { Length: >= 4 } && inf.Name != null && !NamesSimilar(inf.Name, mmInf.Name)
            // viele GGUF tragen als Namen nur „Src“ o. Ä. (vom Umwandeln): dann zählen Datei- und Ordnername des Modells
            && !new[] { Path.GetFileName(e.ModelFile), Path.GetFileName(Path.GetDirectoryName(e.ModelFile) ?? "") }
                    .Any(n => n.Length >= 4 && NamesSimilar(n, mmInf.Name)))
            w.Add(Lang.T("models.theMmprojFile0", mmInf.Name, inf.Name));
        Warn(w.Count > 0 ? string.Join("\n", w) : null, color);
    }

    private static bool NamesSimilar(string a, string b)
    {
        static string Base(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]", "");
        string x = Base(a), y = Base(b);
        int n = Math.Min(Math.Min(x.Length, y.Length), 6);
        return n == 0 || x[..n] == y[..n];
    }

    /// <summary>Warnung in der festen Zeile unter dem Kopf: mehrere Hinweise mit „·“ getrennt, zu lange enden mit „…“ (ganz im Tooltip).</summary>
    private void Warn(string? text, string color)
    {
        warning.Text = text?.Replace("\n", "  ·  ") ?? "";
        warning.Fg(color);
        Tip(warning, text);
    }

    // ================================================================== Passend einstellen

    private void Fit()
    {
        if (IsExlCurrent) { FitExl(); return; }
        if (edited == null || CurrentInfo is not GgufInfo info) return;
        Fit(edited, info, edited.ExtraSize);
        filling = true;
        try { FillForm(edited, info); } finally { filling = false; }
        FormChanged();
    }

    private void Fit(LlamaSettings e, GgufInfo g, long mm) => LlamaModels.Fit(e, g, mm, Budget);

    // ================================================================== Speichern, Messen, Entfernen

    private async Task SaveAsync()
    {
        if (IsExlCurrent) { await SaveExlAsync(); return; }
        if (IsFlmCurrent) { await SaveFlmAsync(); return; }
        if (IsBasaltCurrent) { await SaveBasaltAsync(); return; }
        if (sEdited != null && current is ModelItem { Model.Kind: "Strata" }) { await SaveStrataAsync(); return; }
        if (edited == null || current == null) return;
        LlamaSettings e = edited;
        if (ModelBlock.WithoutPrefix(e.Name).Length == 0) { Status(Lang.T("models.pleaseEnterAName"), K.Red); return; }
        if (!ParamsValid()) return;
        if (ReadContext(context.Text ?? "") == null) { Status(Lang.T("models.pleaseEnterTheContext"), K.Red); return; }
        save.IsEnabled = false;
        try
        {
            string id;
            if (current is ModelItem mp)
            {
                id = mp.Model.Id;
                List<string> updated = e.ApplyBlock(mp.Block!);
                // nur zwischen gpu und cpu verschieben – eigene Gruppen bleiben
                string? groupName = mp.Group is "gpu" or "cpu" or null ? (e.Placement == Placement.Cpu ? "cpu" : "gpu") : null;
                ConfigFile.ReplaceBlock(id, updated, groupName);
            }
            else
            {
                var d = (FileItem)current;
                if (LlamaModels.Used().Contains(d.FileName)
                    && !await YesNo(Lang.T("models.0IsAlreadyAdded", d.FileName)))
                {
                    save.IsEnabled = true;
                    return;
                }
                id = LlamaModels.AddEntry(LlamaModels.SuggestId(d.FileName), e, d.FileName, null);
            }
            changed = false;
            Status(Lang.T("models.savedLlamaSwapRestarts"), K.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            if (restarted) Status(Lang.T("models.savedLlamaSwapHas"), K.Green);
            else Status(Lang.T("models.saved") + RestartDeferred, K.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, K.Red); save.IsEnabled = true; }
    }

    /// <summary>
    /// llama-swap neu starten, damit die Änderung gilt – aber nur, wenn gerade nichts läuft (Bild in Arbeit, Modell
    /// geladen); sonst holt der Manager es nach, sobald frei. now = sofort (Dateien des Modells werden gleich gelöscht).
    /// true = neu gestartet, false = vorgemerkt.
    /// </summary>
    private async Task<bool> RestartAsync(bool now = false)
    {
        MarkChanged = true;
        clock.Stop();
        try { return await restartSwap(!now); }
        finally { if (!closed) clock.Start(); }
    }

    /// <summary>Statuszeile, wenn der Neustart vorgemerkt ist.</summary>
    private static readonly string RestartDeferred = Lang.T("models.llamaSwapRestartsAs");

    /// <summary>GGUF-Dateien (inkl. aller Teile) dieses Modells, die kein anderes Modell nutzt.</summary>
    private static List<string> OwnFiles(ConfigFile.Model m, IReadOnlyCollection<string> alsoRemoved)
    {
        List<ConfigFile.Model> all = ConfigFile.Models();
        var others = all.Where(x => x.Id != m.Id && !alsoRemoved.Contains(x.Id)).SelectMany(x => x.Gguf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        foreach (string f in m.Gguf.Where(f => !others.Contains(f)))
            files.AddRange(FileParts(f));
        return files.Distinct(StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<string> FileParts(string f) => LlamaModels.FileParts(f);

    private async Task RemoveAsync()
    {
        if (IsExlCurrent) { await RemoveExlAsync(); return; }
        if (IsFlmCurrent) { await RemoveFlmAsync(); return; }
        if (IsBasaltCurrent) { await RemoveBasaltAsync(); return; }
        if (current is FileItem d)
        {
            List<string> parts = FileParts(d.FileName).ToList();
            if (!await YesNo(Lang.T("images.move01To", string.Join(", ", parts.Select(Path.GetFileName)), Gb(d.Size)), HintKind.Warning)) return;
            try { await Task.Run(() => { foreach (string f in parts) FileOps.Trash(f); }); }
            catch (Exception ex) { Status(ex.Message, K.Red); return; }
            current = null;
            changed = false;
            await LoadListAsync();
            return;
        }
        if (current is not ModelItem mp) return;
        ConfigFile.Model m = mp.Model;
        List<string>? aliases = await AskAliasesAsync(mp);
        if (aliases == null) return;
        var ids = new List<string> { m.Id };
        ids.AddRange(aliases);
        List<string> files = m.Kind == "llama.cpp" ? OwnFiles(m, aliases) : new();
        // Strata-Preset nur löschen, wenn kein verbleibender Eintrag (Alias) es noch nutzt
        bool deletePreset = m.Kind == "Strata" && m.StrataPreset != null
            && !ConfigFile.Models().Any(o => !ids.Contains(o.Id) && string.Equals(o.StrataPreset, m.StrataPreset, StringComparison.OrdinalIgnoreCase));
        bool? withFiles;   // true = Eintrag und Dateien, false = nur der Eintrag, null = abgebrochen
        if (files.Count > 0)
            withFiles = await YesNoCancel(
                Lang.T("models.remove01From", mp.Name, m.Id) +
                string.Join("\n", files.Select(f => "  • " + Path.GetFileName(f))) + $"\n({Gb(files.Sum(f => new FileInfo(f).Length))})\n\n" +
                Lang.T("models.yesEntryAndFiles"));
        else
            withFiles = await OkCancel(Lang.T("models.reallyRemove01", mp.Name, m.Id) +
                (deletePreset ? Lang.T("models.nNtheStrataPreset2", m.StrataPreset) : ""), HintKind.Warning)
                ? false : null;
        if (withFiles == null) return;
        remove.IsEnabled = false;
        try
        {
            if (deletePreset && Setup.StrataPresent())
            {
                Status(Lang.T("models.deletingStrataPreset"), K.Yellow);
                if (!await Strata.DeletePresetAsync(m.StrataPreset!))
                    throw new Exception(Lang.T("models.strataPreset0Could", m.StrataPreset));
            }
            foreach (string id in ids.Where(loaded.Contains)) await swap.UnloadAsync(id);
            ConfigFile.Remove(ids);
            foreach (string id in ids) ModelTests.Forget(id);
            if (withFiles == true) await Task.Run(() => { foreach (string f in files) FileOps.Trash(f); });
            else if (files.Count > 0) ManagerLog.Event($"Dateien bleiben (nur Eintrag entfernt): {string.Join(", ", files)}");
            current = null;
            changed = false;
            Status(Lang.T("models.removedLlamaSwapRestarts"), K.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync();
            Status(Lang.T("models.removedId", m.Id) + (aliases.Count > 0 ? Lang.T("models.with0AliasEs", aliases.Count) : "") + (withFiles == true && files.Count > 0 ? Lang.T("models.0FileSIn", files.Count) : ".") + (restarted ? "" : RestartDeferred),
                   restarted ? K.Green : K.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, K.Red); }
        finally { remove.IsEnabled = true; }
    }

    private void Status(string text, string color)
    {
        if (closed) return;
        detailStatus.Text = text;
        detailStatus.Fg(color);
    }

    // ================================================================== Datei wählen, mmproj nachladen

    private async Task<IStorageFolder?> StartFolderAsync() =>
        await StorageProvider.TryGetFolderFromPathAsync(Directory.Exists(Paths.Downloads) ? Paths.Downloads : Paths.Root);

    private async Task ChooseFileAsync()
    {
        IReadOnlyList<IStorageFile> picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Lang.T("models.chooseGgufFile"), AllowMultiple = false, SuggestedStartLocation = await StartFolderAsync(),
            FileTypeFilter = new[] { new FilePickerFileType(Lang.T("models.ggufModelGguf")) { Patterns = new[] { "*.gguf" } } },
        });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not string path) return;
        // Liegt die Datei schon im Modellordner (auch in einem Unterordner), bleibt sie dort; sonst in einen eigenen Ordner
        string full = Path.GetFullPath(path);
        bool inside = full.StartsWith(LlamaModels.ModelFolder + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        string f = inside ? LlamaModels.Rel(full) : LlamaModels.RelPath(Path.GetFileName(full));
        if (!inside)
        {
            string target = LlamaModels.Full(f);
            if (File.Exists(target)) { await Dialog(Lang.T("models.dataModelsLlamaCpp2", f), HintKind.Warning, 0, "OK"); return; }
            if (!await OkCancel(Lang.T("models.move0ToData3", Path.GetFileName(full), LlamaModels.FolderOf(full)))) return;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Status(Lang.T("models.movingToDataModels3"), K.Yellow);
            try { await Task.Run(() => File.Move(full, target, false)); }
            catch (Exception ex) { Status(ex.Message, K.Red); return; }
        }
        if (f.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
        {
            Status(Lang.T("models.0IsAnImage", f), K.Green);
            if (current != null) Display(current);
            return;
        }
        if (Lora.IsLora(f))
        {
            Status(Lang.T("lora.fileIsLora", f), K.Green);
            if (current != null) Display(current);
            return;
        }
        await LoadListAsync(selectedFile: f);
    }

    private async Task LoadMmprojLaterAsync()
    {
        if (current is not ModelItem mp || mp.Origin == null || mp.E == null) return;
        string repo = mp.Origin;
        mmprojLoad.IsEnabled = false;
        download = new CancellationTokenSource();
        try
        {
            Status(Lang.T("models.searchingMmprojIn") + repo + " …", K.Yellow);
            (_, List<GgufVariant> proj) = await LlamaModels.FilesAsync(repo, download.Token);
            if (proj.Count == 0) { Status(Lang.T("models.theRepoHasNo"), K.Red); return; }
            GgufVariant p = proj.FirstOrDefault(m => m.Label.Contains("F16", StringComparison.OrdinalIgnoreCase)) ?? proj[0];
            // in den Ordner des Modells (alte Ablage ohne Ordner: wie bisher mit Modellnamen davor)
            string modelRel = LlamaModels.RelOfCmd(mp.E.ModelPath);
            string modelDir = Path.GetDirectoryName(Paths.Native(modelRel))?.Replace('\\', '/') ?? "";
            string target = modelDir.Length > 0 ? modelDir + "/" + Path.GetFileName(p.FirstFile)
                                                : LlamaModels.SuggestId(modelRel) + "-" + p.FirstFile;
            await LlamaModels.LoadAsync(repo, p.FilePaths, _ => target, new Progress<(string Text, double Share)>(x => Status(x.Text, K.Yellow)), download.Token);
            filling = true;
            try
            {
                if (!mmproj.Items.Contains(target)) mmproj.Items.Add(target);
                mmproj.SelectedItem = target;
            }
            finally { filling = false; }
            FormChanged();
            Status(Lang.T("models.0LoadedAndSelected", target), K.Green);
        }
        catch (OperationCanceledException) { Status(Lang.T("images.cancelled"), K.Red); }
        catch (Exception ex) { Status(ex.Message, K.Red); }
        finally { download?.Dispose(); download = null; mmprojLoad.IsEnabled = true; }
    }

    // ================================================================== Hugging Face

    private async Task ShowHfAsync()
    {
        if (changed && detail.IsVisible && current is ModelItem && !await YesNo(Lang.T("images.theChangesAreNot")))
            return;
        ShowHfPage();
    }

    private void ShowHfPage()
    {
        changed = false;
        detail.IsVisible = missingPanel.IsVisible = false;
        if (engine == Engine.Flm) PrepareFlm();
        else if (engine == Engine.Basalt) PrepareBasalt();
        else PrepareHf(engine == Engine.Exl);
        hf.IsVisible = true;
        SetSelection(-1);
        lastSelection = -1;
        hfSearch.Focus();
        if (hfFlm && Flm.Catalog == null) _ = LoadFlmCatalogAsync();
        if (hfBasalt && hfResults.Items.Count == 0) _ = HfSearchAsync();
    }

    private async Task HfSearchAsync()
    {
        string t = (hfSearch.Text ?? "").Trim();
        if (hfFlm) { FillFlmFamilies(t); return; }
        // leer: alle Repos, sortiert wie in der Auswahl (Downloads, Likes, Neueste, Trends)
        hfCts?.Cancel();
        hfCts = new CancellationTokenSource();
        CancellationToken ct = hfCts.Token;
        hfResults.Items.Clear();
        ResetScroll(hfResults);
        try
        {
            if (t.Contains('/') && LlamaModels.RepoFrom(t) is string repo)
            {
                AddHfResult(new HfModel { Id = repo });
                hfResults.SelectedIndex = 0;
                return;
            }
            HfReport(Lang.T("models.searching"), K.Yellow);
            string sort = hfSort.SelectedIndex switch { 1 => "likes", 2 => "lastModified", 3 => "trendingScore", _ => "downloads" };
            List<HfModel> found = await HuggingFace.SearchAsync(t, sort, ct, hfBasalt ? "basalt" : hfExl ? "exl3" : "gguf",
                                                             hfOnlyImage.IsChecked == true, !hfExl && hfOnlyVideo.IsChecked == true,
                                                             !hfExl && !hfBasalt && hfOnlyAudio.IsChecked == true);
            if (ct.IsCancellationRequested) return;
            foreach (HfModel m in found) AddHfResult(m);
            HfReport(found.Count == 0 ? Lang.T("images.nothingFound") : Lang.T("models.0ReposPickOne", found.Count), found.Count == 0 ? K.Red : K.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HfReport(Lang.T("images.searchFailed") + ex.Message, K.Red); }
    }

    private void AddHfResult(HfModel m) => hfResults.Items.Add(Row(m, 44, (g, r) => DrawHfResult(g, r, m)));

    private static void DrawHfResult(DrawingContext g, Rect r, HfModel m)
    {
        string kind = m.HasAudio == true && m.MmprojImage == false ? Lang.T("models.audioText")
                      : m.PipelineTask == null && m.Family?.Vision != true ? "" : !m.Image ? m.TaskText : m.Video ? Lang.T("models.imageVideoText") : Lang.T("models.imageText");
        if (m.HasAudio == true && m.MmprojImage != false) kind = (kind.Length > 0 ? kind + " + " : "") + Lang.T("models.audio");
        Draw.Text(g, m.Id, new Rect(10, 4, r.Width - 210, 20), K.Text, bold: true);
        if (kind.Length > 0)
            Draw.Text(g, kind, new Rect(r.Width - 195, 5, 185, 20), m.Image ? K.Green : K.Dimmed, Draw.Small, right: true);
        var parts = new List<string>();
        if (m.Parameter > 0) parts.Add(Gguf.ParameterText(m.Parameter) + Lang.T("models.parametersSuffix"));
        if (m.Architecture != null) parts.Add(m.Architecture);
        else if (m.Family != null) parts.Add(m.Family.Name);
        if (m.Downloads > 0) parts.Add("↓ " + HuggingFace.Number(m.Downloads));
        if (m.Likes > 0) parts.Add("♥ " + HuggingFace.Number(m.Likes));
        if (m.MarkChanged is DateTime d) parts.Add(d.ToString("dd.MM.yyyy"));
        Draw.Text(g, string.Join("  ·  ", parts), new Rect(10, 23, r.Width - 20, 18), K.Dimmed, Draw.Small);
    }

    private void ClearHfChips() => hfChips.Children.Clear();

    private void AddHfChip(Control chip) => hfChips.Children.Add(chip);

    private async Task ShowHfRepoAsync(HfModel selection)
    {
        hfCts?.Cancel();
        hfCts = new CancellationTokenSource();
        CancellationToken ct = hfCts.Token;
        hfModel = null;
        hfHeader = null;
        hfVariants.Items.Clear();
        hfMmproj.Items.Clear();
        ClearHfChips();
        hfTitle.Text = selection.Id;
        hfInfo.Text = "";
        hfLink.Tag = "https://huggingface.co/" + selection.Id;
        hfLink.Content = Lang.T("models.openOnHuggingFace");
        hfLink.IsVisible = true;
        CheckHfButton();
        HfReport(Lang.T("models.loadingDetailsAndFile"), K.Yellow);
        try
        {
            Task<HfModel> infoT = HuggingFace.InfoAsync(selection.Id, ct);
            Task<(List<GgufVariant> Models, List<GgufVariant> Mmproj)> filesT = LlamaModels.FilesAsync(selection.Id, ct);
            HfModel m;
            try { m = await infoT; } catch (Exception ex) when (ex is not OperationCanceledException) { m = selection; HfReport(ex.Message, K.Red); }
            (List<GgufVariant> models2, List<GgufVariant> proj) = await filesT;
            if (ct.IsCancellationRequested) return;
            hfModel = m;
            hfCache[m.Id] = m;
            hfMmprojList = proj;

            if (proj.Count > 0)
            {
                int f16 = proj.FindIndex(p => p.Label.Contains("F16", StringComparison.OrdinalIgnoreCase));
                await HuggingFace.CheckAudioAsync(m, proj[Math.Max(0, f16)].FilePaths[0], ct);
                if (ct.IsCancellationRequested) return;
            }
            ShowHfChips(m, null, proj.Count > 0);
            var info = new List<string>();
            if (m.Base != null) info.Add(Lang.T("models.baseModel") + m.Base);
            if (m.License != null) info.Add(Lang.T("images.license2") + m.License);
            if (m.MarkChanged is DateTime d) info.Add(Lang.T("models.updatedOn") + d.ToString("dd.MM.yyyy"));
            if (m.Downloads > 0) info.Add("↓ " + Lang.T("models.downloads30Days", HuggingFace.Number(m.Downloads)));
            if (m.Likes > 0) info.Add($"♥ {HuggingFace.Number(m.Likes)}");
            if (m.Locked) info.Add(Lang.T("models.accessOnlyAfterLogin"));
            hfInfo.Text = string.Join("   ·   ", info);

            foreach (GgufVariant v in models2)
            {
                GgufVariant variant = v;
                hfVariants.Items.Add(Row(variant, 30, (g, r) => DrawHfVariant(g, r, variant)));
            }
            hfMmproj.Items.Add(Lang.T("models.noneTextOnly"));
            foreach (GgufVariant p in proj) hfMmproj.Items.Add(p);
            int preferred = proj.FindIndex(p => p.Label.Contains("F16", StringComparison.OrdinalIgnoreCase));
            hfMmproj.SelectedIndex = proj.Count == 0 ? 0 : 1 + Math.Max(0, preferred);
            if (models2.Count == 0) { HfReport(Lang.T("models.noGgufModelFiles"), K.Red); return; }
            int q4 = models2.FindIndex(v => v.Label.Contains("Q4_K_M", StringComparison.OrdinalIgnoreCase));
            GgufVariant sample = models2[q4 >= 0 ? q4 : models2.Count / 2];
            Select(hfVariants, sample);

            HfReport(Lang.T("models.readingTheGgufHeader"), K.Yellow);
            hfHeader = await HuggingFace.HeaderAsync(m.Id, sample.FilePaths[0], sample.FirstSize, sample.Size, ct);
            if (ct.IsCancellationRequested) return;
            ShowHfChips(m, hfHeader, proj.Count > 0);
            Redraw(hfVariants);
            // Vorauswahl: größte Variante, die bei gewähltem Kontext ganz auf die GPU passt; sonst (MoE) die größte für RAM + VRAM
            if (Budget > 0 && hfPlacement.SelectedIndex != 2)
            {
                GgufVariant? top = models2.Where(v => HfChecks(v)?[0].Fit == Fitness.Good).OrderByDescending(v => v.Size)
                                          .FirstOrDefault(v => v.Size <= sample.Size * 1.6);
                if (top != null) { Select(hfVariants, top); hfPlacement.SelectedIndex = 0; }
                else if (hfHeader?.IsMoe == true && models2.Where(v => HfChecks(v)?[1].Fit == Fitness.Good).OrderByDescending(v => v.Size)
                                                           .FirstOrDefault(v => v.Size <= sample.Size * 1.6) is GgufVariant h)
                {
                    Select(hfVariants, h);
                    hfPlacement.SelectedIndex = 1;
                }
            }
            HfReport(proj.Count > 0 || !m.Image
                ? Lang.T("models.chooseAVariantRight")
                : Lang.T("models.cautionAccordingToHugging"), proj.Count > 0 || !m.Image ? K.Dimmed : K.Yellow);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HfReport(ex.Message, K.Red); }
        CheckHfButton();
    }

    private void ShowHfChips(HfModel m, GgufInfo? header, bool hasMmproj)
    {
        ClearHfChips();
        AddHfChip(Chip("Text", K.Text));
        if (m.Image && hasMmproj)
        {
            AddHfChip(Chip(Lang.T("models.image2"), K.Green, Lang.T("models.understandsImagesWithThe")));
            AddHfChip(m.Video ? Chip(Lang.T("models.video2"), K.Green, Lang.T("models.videoHfTip"))
                         : Chip(Lang.T("models.noVideo"), K.Dimmed, Lang.T("models.noVideoTip")));
        }
        else if (m.Image) AddHfChip(Chip(Lang.T("models.imageMmprojMissingIn"), K.Yellow));
        else if (hasMmproj && m.MmprojImage != false) AddHfChip(Chip(Lang.T("models.imageMmprojPresent"), K.Green));
        else AddHfChip(Chip(Lang.T("models.noImage"), K.Dimmed));
        if (m.HasAudio == true) AddHfChip(Chip(Lang.T("models.audio2"), K.Green, Lang.T("models.audioTip")));
        if (m.Tools || header?.CanUseTools == true) AddHfChip(Chip(Lang.T("models.tools"), K.Blue));
        if (m.Thinking || header?.CanThink == true) AddHfChip(Chip(Lang.T("models.thinking"), K.Blue));
        if (header?.IsMoe == true) AddHfChip(Chip(Lang.T("models.moeExperts", header.ExpertsActive, header.Experts), K.Yellow));
        if (m.Parameter > 0) AddHfChip(Chip(Gguf.ParameterText(m.Parameter) + Lang.T("models.parametersSuffix"), K.Text));
        if (m.Architecture != null) AddHfChip(Chip(m.Architecture, K.Dimmed));
        if (header?.Layers > 0) AddHfChip(Chip(Lang.T("models.layersCount", header.Layers), K.Dimmed));
        int ctx = header?.ContextTrained > 0 ? header.ContextTrained : m.Context;
        if (ctx > 0) AddHfChip(Chip(Lang.T("models.maxContext", ctx / 1024), K.Dimmed));
    }

    private int HfContextValue => int.Parse(((string?)hfContext.SelectedItem ?? "32k").TrimEnd('k')) * 1024;

    /// <summary>Betriebsarten der Auswahl „Läuft auf“ bei GGUF – wie im Modelle-Fenster und in der Testtabelle.</summary>
    private static readonly string[] HfGgufPlaces = { Lang.T("models.vramOnly"), "RAM + VRAM", Lang.T("models.cpuOnly") };

    /// <summary>
    /// Eignung einer GGUF-Variante je Betriebsart (nur VRAM, RAM + VRAM, nur CPU) bei gewähltem Kontext und Bild-Datei, mit den
    /// Standardwerten beim Eintragen (GPU: KV-Cache q8_0, CPU: f16). null = GGUF-Kopf noch nicht gelesen.
    /// </summary>
    private ModeCheck[]? HfChecks(GgufVariant v)
    {
        if (hfHeader == null) return null;
        GgufInfo g = hfHeader.Scaled(v.Size);
        long mm = hfMmproj.SelectedItem is GgufVariant p ? p.Size : 0;
        int ctx = Math.Min(HfContextValue, g.ContextTrained > 0 ? g.ContextTrained : int.MaxValue);
        long ram = LlamaModels.RamBudget(SystemInfo.Ram().Total);
        ModeCheck[] gpuChecks = LlamaModels.Check(LlamaModels.Defaults("hf.gguf", null, true, ctx), g, mm, Budget, ram);
        ModeCheck cpuCheck = LlamaModels.Check(LlamaModels.Defaults("hf.gguf", null, false, ctx), g, mm, Budget, ram)[2];
        return new[] { gpuChecks[0], gpuChecks[1], cpuCheck };
    }

    private void DrawHfVariant(DrawingContext g, Rect r, GgufVariant v)
    {
        bool exists = File.Exists(LlamaModels.Full(LlamaModels.RelPath(v.FirstFile))) || File.Exists(LlamaModels.Full(Path.GetFileName(v.FirstFile)));
        // Nur CPU: eine Spalte (RAM); sonst zwei Spalten – nur VRAM und RAM + VRAM (wie bei exllamav3)
        bool cpu = hfPlacement.SelectedIndex == 2;
        double cols = cpu ? 260 : 460;
        Draw.Text(g, v.Label + (exists ? Lang.T("models.alreadyLoaded") : ""), new Rect(10, 0, r.Width - cols - 150, r.Height), K.Text, vcenter: true);
        Draw.Text(g, Gb(v.Size) + (v.FilePaths.Count > 1 ? Lang.T("models.partsCount", v.FilePaths.Count) : ""),
                  new Rect(r.Width - cols - 140, 0, 130, r.Height), K.Dimmed, right: true, vcenter: true);
        if (HfChecks(v) is not ModeCheck[] c)
        {
            Draw.Text(g, hfHeader == null ? "…" : "", new Rect(r.Width - 210, 0, 200, r.Height), K.Dimmed, right: true, vcenter: true);
            return;
        }
        if (cpu)
        {
            ModeCheck k = c[2];
            string ct = $"RAM ≈ {Gb(k.Use.Ram)}  {(k.Fit == Fitness.Bad ? "✗" : "~")} {k.Text}";
            Draw.Text(g, ct, new Rect(r.Width - cols, 0, cols - 10, r.Height), PlacementSwitch.ColorOf(k.Fit), right: true, vcenter: true);
            return;
        }
        (string rating, string f) = Rating(c[0].Use.Gpu);
        string text = $"VRAM ≈ {Gb(c[0].Use.Gpu)}" + (rating.Length > 0 ? $"  {(rating == Lang.T("fit.good") ? "✓" : rating == Lang.T("fit.tight") ? "~" : "✗")} {rating}" : "");
        Draw.Text(g, text, new Rect(r.Width - cols, 0, 200, r.Height), f, right: true, vcenter: true);
        // RAM + VRAM: Zahlen nur, wenn es nicht ganz in den VRAM passt – sonst „nicht nötig“
        ModeCheck h = c[1];
        string ht = h.Fit switch
        {
            Fitness.NotNeeded => Lang.T("models.ramVramNotNeeded"),
            Fitness.Good => $"{Gb(h.Use.Gpu)} + {Gb(h.Use.Ram)} RAM  ✓",
            Fitness.Tight => Lang.T("models.hybridSlow", Gb(h.Use.Gpu), Gb(h.Use.Ram)),
            Fitness.Unknown => "",
            _ => $"RAM + VRAM  ✗ {h.Text}",
        };
        Draw.Text(g, ht, new Rect(r.Width - 250, 0, 240, r.Height), PlacementSwitch.ColorOf(h.Fit), right: true, vcenter: true);
    }

    /// <summary>Gewählte Variante bzw. Betriebsart: Aufteilung der Schätzung in der Statuszeile (GGUF hier, EXL3 im Exllama-Teil).</summary>
    private void HfVariantChanged()
    {
        if (hfFlm) { FlmVariantChanged(); return; }
        if (hfBasalt) { BasaltVariantChanged(); return; }
        if (hfExl) { HfExlVariantChanged(); return; }
        if (download != null || Selected(hfVariants) is not GgufVariant v || HfChecks(v) is not ModeCheck[] c) return;
        int mode = Math.Clamp(hfPlacement.SelectedIndex, 0, 2);
        ModeCheck k = c[mode];
        Estimate s = k.Use;
        string split = mode switch
        {
            0 => Lang.T("models.weights0Context1", Gb(s.Weights), Gb(s.Context), Gb(s.Buffer)) + (s.Image > 0 ? $" + Bild {Gb(s.Image)}" : "") + $" ≈ {Gb(s.Gpu)} VRAM",
            1 when k.Fit == Fitness.NotNeeded => Lang.T("models.fitsFullyIntoVram", Gb(s.Gpu), Gb(s.Ram)),
            1 => $"VRAM ≈ {Gb(s.Gpu)} + RAM ≈ {Gb(s.Ram)}" + (k.Ideal.CpuMoe > 0 ? Lang.T("models.0LayersWithExperts", k.Ideal.CpuMoe)
                 : k.Ideal.Placement == Placement.Mixed ? Lang.T("models.0LayersOnThe", k.Ideal.GpuLayers) : $" – {k.Text}"),
            _ => Lang.T("models.ramBreakdown", Gb(s.Ram), Gb(s.WeightsRam), Gb(s.ContextRam), k.Text),
        };
        HfReport($"{v.Label}, {HfGgufPlaces[mode]}: {split}", k.Fit == Fitness.Bad ? K.Red : K.Dimmed);
    }

    private void CheckHfButton() =>
        hfLoad.IsEnabled = download == null && (hfFlm ? Selected(hfVariants) is FlmModel
                                                : hfBasalt ? Selected(hfVariants) is BasaltPack
                                                : hfModel != null && Selected(hfVariants) is GgufVariant or Exl3Variant);

    private void HfReport(string text, string color)
    {
        hfStatus.Text = text;
        hfStatus.Fg(color);
    }

    private async Task HfDownloadAsync()
    {
        if (hfFlm) { await FlmDownloadAsync(); return; }
        if (hfBasalt) { await BasaltDownloadAsync(); return; }
        if (hfExl) { await HfExlDownloadAsync(); return; }
        if (hfModel == null || Selected(hfVariants) is not GgufVariant v) return;
        string repo = hfModel.Id;
        GgufVariant? proj = hfMmproj.SelectedItem as GgufVariant;
        int mode = Math.Clamp(hfPlacement.SelectedIndex, 0, 2);   // 0 = nur VRAM, 1 = RAM + VRAM, 2 = nur CPU
        int ctx = Math.Min(HfContextValue, hfHeader?.ContextTrained > 0 ? hfHeader.ContextTrained : int.MaxValue);
        if (LlamaModels.Used().Contains(LlamaModels.RelPath(v.FirstFile))
            && !await YesNo(Lang.T("models.0IsAlreadyAdded2", v.FirstFile)))
            return;

        download = new CancellationTokenSource();
        hfLoad.IsEnabled = false;
        hfCancel.Content = Lang.T("models.cancelDownload");
        hfProgress.IsVisible = true;
        hfProgress.Value = 0;
        var progress = new Progress<(string Text, double Share)>(x =>
        {
            HfReport(x.Text, K.Yellow);
            if (x.Share >= 0) hfProgress.Value = Math.Clamp((int)(x.Share * 1000), 0, 1000);
        });
        try
        {
            // je Modell ein Ordner: Data/Models/llama.cpp/<Modell>/ mit allen Teilen und der mmproj
            await LlamaModels.LoadAsync(repo, v.FilePaths, p => LlamaModels.RelPath(v.FirstFile, p), progress, download.Token);
            string file = LlamaModels.RelPath(v.FirstFile);
            string? projName = null;
            if (proj != null)
            {
                projName = LlamaModels.RelPath(v.FirstFile, proj.FirstFile);
                string target = projName;
                hfProgress.Value = 0;
                await LlamaModels.LoadAsync(repo, proj.FilePaths, _ => target, progress, download.Token);
            }
            LlamaSettings e = LlamaModels.Defaults(file, projName, mode != 2, ctx, hfModel?.Video == true ? true : null);
            GgufInfo? info = Gguf.Read(LlamaModels.Full(file));
            bool hybrid = false;
            if (info != null && mode == 1
                && LlamaModels.Check(e, info, e.ExtraSize, Budget, LlamaModels.RamBudget(SystemInfo.Ram().Total))[1] is { Fit: not (Fitness.Bad or Fitness.Unknown) } h)
            {
                // RAM + VRAM gewählt: ideale Aufteilung übernehmen (MoE: wenige Experten im RAM, sonst Schichten aufteilen)
                e = h.Ideal;
                hybrid = true;
            }
            else if (info != null && mode != 2) Fit(e, info, e.ExtraSize);
            string id = LlamaModels.AddEntry(LlamaModels.SuggestId(file), e, file, repo);
            download.Dispose();
            download = null;
            HfReport(Lang.T("models.added"), K.Yellow);
            hfProgress.IsVisible = false;
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            string how = hybrid ? (e.CpuMoe > 0 ? Lang.T("models.ramVram0Layers", e.CpuMoe) : Lang.T("models.ramVram0Layers2", e.GpuLayers))
                : mode == 0 && e.Placement == Placement.Cpu ? Lang.T("models.doesNotFitInto")
                : mode == 0 && (e.Placement != Placement.Gpu || e.CpuMoe > 0) ? Lang.T("models.doesNotFullyFit")
                : ".";
            Status(Lang.T("models.0IsAdded", id) + how + (restarted ? Lang.T("models.adjustTheSettingsHere") : RestartDeferred), restarted ? K.Green : K.Yellow);
        }
        catch (OperationCanceledException) { HfReport(Lang.T("models.cancelledPartlyDownloadedFiles3"), K.Red); }
        catch (Exception ex) { HfReport(ex.Message, K.Red); }
        finally
        {
            download?.Dispose();
            download = null;
            hfCancel.Content = Lang.T("models.cancel");
            if (!closed) { hfProgress.IsVisible = false; CheckHfButton(); }
        }
    }

    // ================================================================== Schließen

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (!closeConfirmed && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            string? question = testCts != null ? Lang.T("models.aTestIsRunning")
                : download != null ? Lang.T("models.aDownloadIsRunning")
                : changed && current is ModelItem ? Lang.T("models.theChangesAreNot")
                : null;
            if (question != null)
            {
                e.Cancel = true;
                _ = ConfirmCloseAsync(question);
                return;
            }
        }
        clock.Stop();
        hfCts?.Cancel();
    }

    private async Task ConfirmCloseAsync(string question)
    {
        if (!await YesNo(question)) return;
        testCts?.Cancel();   // beendet den Testserver
        download?.Cancel();
        closeConfirmed = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        clock.Stop();
        hfCts?.Cancel();
        suggestCts?.Cancel();
        base.OnClosed(e);
    }
}
