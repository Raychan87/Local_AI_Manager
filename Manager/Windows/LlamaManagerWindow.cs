using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Modelle verwalten – ein Fenster mit Reitern je Engine: llama.cpp, Strata, exllamav3, FastFlowLM (NPU, nur mit passender
/// Hardware). Links die Modelle aus config.yaml
/// (und noch nicht eingetragene GGUF-Dateien bzw. EXL3-Ordner), rechts Fähigkeiten, Einstellungen (Kontext, KV-Cache …)
/// und der geschätzte bzw. gemessene Grafikspeicher. „Von Hugging Face“ sucht Modelle, zeigt Infos und je Variante, ob sie
/// in die Grafikkarte passt. Fehlt die Engine eines Reiters, bietet er die Installation an.
/// Die exllamav3-Teile stehen in LlamaManagerWindow.Exllama.cs, die FastFlowLM-Teile in LlamaManagerWindow.Flm.cs.
/// </summary>
internal sealed partial class LlamaManagerWindow : WindowBase
{
    private const long Reserve = LlamaModels.Reserve;   // für Windows/Desktop auf der Grafikkarte freihalten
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
    private readonly Panel missingPanel;
    private readonly Label missingTitle, missingText;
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
        // Basalt: Datei (relativ zu Data\Models\basalt) und Familie aus dem Katalog
        public string? BasaltFile;
        public BasaltFamily? B;
        public bool IsBasalt => Model.Kind == Basalt.Kind;
        public string Name => Model.Name ?? Model.Id;
    }
    private sealed class FileItem : Item { public string FileName = ""; public GgufInfo? Info; public long Size; }

    // ------------------------------------------------------------------ Steuerelemente
    private ListBox list = null!;
    private Label gpuText = null!;
    private Panel detail = null!, hf = null!, right = null!;

    // Detail
    private Label title = null!, subtitle = null!, warning = null!, hfRow = null!, runningText = null!;
    private FlowLayoutPanel capabilities = null!;
    private LinkLabel sourceLink = null!;
    private Panel settingsArea = null!, vramArea = null!;
    private TextBox name = null!, additional = null!, idField = null!;
    private ComboBox context = null!, cacheType = null!, flash = null!, mmproj = null!;
    private (string Item, string Path)? mmprojOutside;   // mmproj außerhalb des Modellordners: Listeneintrag → Pfad aus cmd
    private PlacementSwitch placement = null!;
    private NumberBox layers = null!, cpuMoe = null!, threads = null!, ttl = null!;
    /// <summary>Schichten des gewählten Modells (0 = unbekannt) – für den Text bei „GPU-Schichten“, wenn nicht einstellbar.</summary>
    private int layerCount;
    /// <summary>MoE-Feld zeigen (Modell hat Experten oder es ist schon etwas eingestellt).</summary>
    private bool moeShown;
    private Label layersHint = null!, contextHint = null!, moeHint = null!;
    private Label moeLabel = null!;
    private MemoryBar bar = null!;
    private Label vramText = null!;
    private Button save = null!, discard = null!, measure = null!, remove = null!, fit = null!, mmprojLoad = null!, tune = null!;
    // Modelle, die kein llama.cpp sind (Strata): ID zum Kopieren und Angaben des Presets
    private Panel infoArea = null!;
    private Label infoSection = null!;
    private TextBox infoId = null!;
    private TableLayoutPanel infoTable = null!;
    private Label detailStatus = null!;

    // Hugging Face
    private readonly TextBox hfSearch;
    private readonly ComboBox hfSort, hfPlacement, hfContext, hfMmproj;
    private CheckBox hfOnlyImage = null!, hfOnlyVideo = null!, hfOnlyAudio = null!;
    private Control hfFilterLine = null!;
    private readonly ListBox hfResults, hfVariants;
    private readonly Label hfTitle, hfInfo, hfStatus;
    private readonly FlowLayoutPanel hfChips;
    private readonly LinkLabel hfLink;
    private readonly ProgressLine hfProgress;
    private readonly Button hfLoad, hfCancel;

    // ------------------------------------------------------------------ Zustand
    private Item? current;
    private LlamaSettings? edited;
    private bool changed, filling, switchingSelection;
    private int lastSelection = -1;
    private GpuInfo? gpu;
    private HashSet<string> loaded = new();
    private readonly System.Windows.Forms.Timer clock = new() { Interval = 3000 };
    private CancellationTokenSource? hfCts, download;
    private GgufInfo? hfHeader;
    private HfModel? hfModel;
    private List<GgufVariant> hfMmprojList = new();
    private readonly Dictionary<string, HfModel> hfCache = new();

    /// <summary>Ob config.yaml geändert wurde (llama-swap ist dann schon neu gestartet).</summary>
    public bool MarkChanged { get; private set; }

    private long Budget => LlamaModels.Budget(gpu);
    public LlamaManagerWindow(Icon icon, SwapClient swap, Func<bool, Task<bool>> restartSwap, Func<Task> manageStrata, Func<Tool, Task> install, bool npu = false)
        : base(Lang.T("models.localAiManagerModels"), icon)
    {
        this.swap = swap;
        this.restartSwap = restartSwap;
        this.manageStrata = manageStrata;
        this.install = install;
        Engine? startEngine = npu ? Engine.Flm : null;
        // Feste Größe: jede Karte hat ihren festen Platz, nichts verschiebt sich
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(S(1344), S(840));
        KeyPreview = true;
        var tips = Skin.Tip(new ToolTip());
        paramTips = tips;

        // ---------------- links: Reiter, Liste + zwei gleich breite Knöpfe nebeneinander
        var left = new Panel { Dock = DockStyle.Left, Width = S(360), Padding = new Padding(S(12), S(10), S(6), S(10)) };
        var shown = new List<(Engine E, string Text)> { (Engine.Llama, "llama.cpp"), (Engine.Strata, "Strata") };
        // exllamav3 nur mit NVIDIA (oder wenn schon installiert), FastFlowLM nur mit passender NPU – wie im Statusfenster
        if (Updater.Shown(Tool.ExLlama)) shown.Add((Engine.Exl, "exllamav3"));
        if (Updater.Shown(Tool.Flm)) shown.Add((Engine.Flm, "FastFlowLM"));
        // Basalt nur mit NVIDIA Blackwell (oder wenn schon installiert)
        if (Updater.Shown(Tool.Basalt)) shown.Add((Engine.Basalt, "Basalt"));
        if (startEngine is Engine want && shown.Any(t => t.E == want)) engine = want;
        var tabBar = new TableLayoutPanel { Dock = DockStyle.Top, Height = S(46), ColumnCount = shown.Count, RowCount = 1, Padding = new Padding(0, 0, 0, S(8)) };
        for (int i = 0; i < shown.Count; i++)
        {
            tabBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / shown.Count));
            var b = MakeButton(shown[i].Text, ThemeColors.Surface);
            b.AutoSize = false;
            b.Dock = DockStyle.Fill;
            b.Margin = new Padding(i == 0 ? 0 : S(3), 0, i == shown.Count - 1 ? 0 : S(3), 0);
            b.Padding = Padding.Empty;
            Engine nr = shown[i].E;
            b.Tag = nr;
            b.Click += async (_, _) => await SwitchEngineAsync(nr);
            tabs.Add(b);
            tabBar.Controls.Add(b, i, 0);
        }
        list = new ListBox
        {
            Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawVariable, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text,
            BorderStyle = BorderStyle.None, IntegralHeight = false,
        };
        var leftButtons = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = S(46), ColumnCount = 2, RowCount = 1, Padding = new Padding(0, S(8), 0, 0) };
        leftButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        leftButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        leftA = MakeButton("+ Hugging Face …", ThemeColors.AccentDark);
        leftB = MakeButton(Lang.T("models.ggufFile"), ThemeColors.Surface);
        foreach (Button b in new[] { leftA, leftB }) { b.AutoSize = false; b.Dock = DockStyle.Fill; }
        leftA.Margin = new Padding(0, 0, S(4), 0);
        leftB.Margin = new Padding(S(4), 0, 0, 0);
        leftTips = tips;
        leftButtons.Controls.Add(leftA, 0, 0);
        leftButtons.Controls.Add(leftB, 1, 0);
        left.Controls.Add(list);
        left.Controls.Add(tabBar);
        left.Controls.Add(leftButtons);

        // ---------------- rechts: Detailseite im festen Raster (LlamaManagerWindow.Layout.cs)
        right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, S(10), S(12), S(10)) };
        BuildDetail(tips);

        // ================= Hugging Face: Listen wachsen mit dem Fenster =================
        var hfTable = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Visible = false };
        hf = hfTable;
        hfSearch = Input(Lang.T("models.searchTermEG"), S(470));
        hfSort = Dropdown(S(140), "Downloads", "Likes", Lang.T("images.newest"), Lang.T("models.trending"));
        Button hfSearchButton = MakeButton(Lang.T("images.search"), ThemeColors.AccentDark);
        hfResults = new ListBox
        {
            Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = S(44), BackColor = ThemeColors.Surface,
            ForeColor = ThemeColors.Text, BorderStyle = BorderStyle.None, IntegralHeight = false, Margin = new Padding(0, S(8), 0, 0),
        };
        hfTitle = new Label { AutoSize = true, Font = new Font("Segoe UI Semibold", 13f), Margin = new Padding(0, S(10), 0, 0) };
        hfChips = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, S(6), 0, 0) };
        hfInfo = Dimmed("");
        hfLink = new LinkLabel { AutoSize = true, LinkColor = ThemeColors.Accent, ActiveLinkColor = ThemeColors.Text, Visible = false, Margin = new Padding(0, S(4), 0, 0) };
        var hfRepo = Column();
        hfRepo.Controls.AddRange(new Control[] { hfTitle, hfChips, hfInfo, hfLink });
        hfVariants = new ListBox
        {
            Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = S(30), BackColor = ThemeColors.Surface,
            ForeColor = ThemeColors.Text, BorderStyle = BorderStyle.None, IntegralHeight = false, Margin = new Padding(0, S(6), 0, 0),
        };
        hfMmproj = Dropdown(S(300));
        hfMmproj.DropDownWidth = S(520);
        hfPlacement = Dropdown(S(180), HfGgufPlaces);
        hfContext = Dropdown(S(90));
        foreach (int k in ContextSteps.Where(k => k <= 256)) hfContext.Items.Add(k + "k");
        hfContext.SelectedItem = "32k";
        hfProgress = new ProgressLine { Dock = DockStyle.Fill, Height = S(10), Visible = false, Margin = new Padding(0, S(10), 0, 0), Style = ProgressBarStyle.Continuous };
        hfStatus = new Label { AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, S(6), 0, 0) };
        hfLoad = MakeButton(Lang.T("models.downloadAdd"), ThemeColors.AccentDark);
        hfCancel = MakeButton(Lang.T("models.cancel"), ThemeColors.Surface);
        hfLoad.Enabled = false;
        var hfButtons = TextLine(hfLoad, hfCancel);
        hfButtons.Margin = new Padding(0, S(8), 0, 0);
        Label Small(string t, int left = 0) => new() { Text = t, AutoSize = true, ForeColor = ThemeColors.Dimmed, Anchor = AnchorStyles.Left, Margin = new Padding(left, S(6), S(8), 0) };
        var hfSettings = TextLine(Small(Lang.T("models.imageUnderstanding")), hfMmproj, Small(Lang.T("models.runsOn"), S(12)), hfPlacement, Small(Lang.T("models.context"), S(12)), hfContext);
        hfSettingsLine = hfSettings;
        hfSettings.Margin = new Padding(0, S(8), 0, 0);
        var variantsHeader = TextLine(Section(Lang.T("models.variantQuantization")), Small(Lang.T("models.smallerLessMemoryA"), S(10)));
        hfVariantsHint = (Label)variantsHeader.Controls[1];
        hfVariantsTitle = (Label)variantsHeader.Controls[0];
        variantsHeader.Margin = new Padding(0, S(6), 0, 0);
        ((Control)variantsHeader.Controls[0]).Margin = new Padding(0, S(2), 0, 0);
        ((Control)variantsHeader.Controls[1]).Margin = new Padding(S(10), S(6), 0, 0);

        void HfRow(Control c, SizeType kind, float val = 0)
        {
            hfTable.RowStyles.Add(kind == SizeType.Percent ? new RowStyle(kind, val) : new RowStyle(SizeType.AutoSize));
            hfTable.Controls.Add(c, 0, hfTable.RowStyles.Count - 1);
        }
        hfTable.RowCount = 0;
        hfHeading = new Label { Text = Lang.T("models.addFromHuggingFace"), AutoSize = true, Font = new Font("Segoe UI Semibold", 15f), Margin = new Padding(0) };
        HfRow(hfHeading, SizeType.AutoSize);
        hfDescription = Dimmed(Lang.T("models.onlyReposWithGguf"));
        HfRow(hfDescription, SizeType.AutoSize);
        HfRow(TextLine(hfSearch, hfSort, hfSearchButton), SizeType.AutoSize);
        hfOnlyImage = new CheckBox { Text = Lang.T("models.image"), AutoSize = true, ForeColor = ThemeColors.Text, Margin = new Padding(S(10), S(4), 0, 0) };
        hfOnlyVideo = new CheckBox { Text = Lang.T("models.video"), AutoSize = true, ForeColor = ThemeColors.Text, Margin = new Padding(S(10), S(4), 0, 0) };
        hfOnlyAudio = new CheckBox { Text = Lang.T("models.audio"), AutoSize = true, ForeColor = ThemeColors.Text, Margin = new Padding(S(10), S(4), 0, 0) };
        hfOnlyImage.CheckedChanged += async (_, _) => await HfSearchAsync();
        hfOnlyVideo.CheckedChanged += async (_, _) => await HfSearchAsync();
        hfOnlyAudio.CheckedChanged += async (_, _) => await HfSearchAsync();
        hfFilterLine = TextLine(Small(Lang.T("models.onlyWith")), hfOnlyImage, hfOnlyVideo, hfOnlyAudio);
        HfRow(hfFilterLine, SizeType.AutoSize);
        HfRow(hfResults, SizeType.Percent, 45);
        HfRow(hfRepo, SizeType.AutoSize);
        HfRow(variantsHeader, SizeType.AutoSize);
        HfRow(hfVariants, SizeType.Percent, 55);
        HfRow(hfSettings, SizeType.AutoSize);
        HfRow(hfProgress, SizeType.AutoSize);
        HfRow(hfStatus, SizeType.AutoSize);
        HfRow(hfButtons, SizeType.AutoSize);
        hfTable.RowCount = hfTable.RowStyles.Count;

        // ================= Engine fehlt =================
        missingTitle = new Label { AutoSize = true, Font = new Font("Segoe UI Semibold", 15f), Margin = new Padding(0) };
        missingText = new Label { AutoSize = true, ForeColor = ThemeColors.Text, Margin = new Padding(0, S(10), 0, 0) };
        missingButton = MakeButton(Lang.T("models.install"), ThemeColors.AccentDark);
        missingButton.Margin = new Padding(0, S(14), 0, 0);
        var missingColumn = Column();
        missingColumn.Controls.AddRange(new Control[] { missingTitle, missingText, missingButton });
        missingPanel = new Panel { Dock = DockStyle.Fill, Visible = false };
        missingPanel.Controls.Add(missingColumn);
        missingButton.Click += async (_, _) => await InstallEngineAsync();

        right.Controls.Add(detail);
        right.Controls.Add(hf);
        right.Controls.Add(missingPanel);
        right.SizeChanged += (_, _) => AdjustWidths();
        Controls.Add(right);
        Controls.Add(left);

        // ---------------- Ereignisse
        list.MeasureItem += MeasureList;
        list.DrawItem += DrawList;
        list.SelectedIndexChanged += (_, _) => SelectionChanged();
        leftA.Click += async (_, _) => await LeftAAsync();
        leftB.Click += async (_, _) => await LeftBAsync();

        foreach (Control c in new Control[] { name, additional }) c.TextChanged += (_, _) => FormChanged();
        foreach (ComboBox c in new[] { cacheType, flash, mmproj }) c.SelectedIndexChanged += (_, _) => FormChanged();
        context.TextChanged += (_, _) => FormChanged();
        foreach (NumberBox n in new[] { layers, cpuMoe, threads, ttl }) n.ValueChanged += (_, _) => FormChanged();
        save.Click += async (_, _) => await SaveAsync();
        discard.Click += (_, _) => { if (current != null) Display(current); };
        measure.Click += async (_, _) => await TestAsync();
        remove.Click += async (_, _) => await RemoveAsync();
        alias.Click += async (_, _) => await CreateAliasAsync();
        tune.Click += async (_, _) => await TuneAsync();
        fit.Click += (_, _) => Fit();
        mmprojLoad.Click += async (_, _) => await LoadMmprojLaterAsync();
        loraFind.Click += async (_, _) => await FindLoraAsync();
        lora.SelectedIndexChanged += (_, _) => FormChanged();
        loraStrength.ValueChanged += (_, _) => FormChanged();
        sourceLink.LinkClicked += (_, _) => { if (sourceLink.Tag is string u) Open(u); };

        hfSearchButton.Click += async (_, _) => await HfSearchAsync();
        hfSearch.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await HfSearchAsync(); } };
        hfResults.DrawItem += DrawHfResult;
        hfResults.SelectedIndexChanged += async (_, _) =>
        {
            if (hfResults.SelectedItem is not HfModel m) return;
            if (hfBasalt) await ShowBasaltRepoAsync(m); else if (hfExl) await ShowHfExlRepoAsync(m); else await ShowHfRepoAsync(m);
        };
        hfResults.SelectedIndexChanged += (_, _) =>
        {
            if (hfResults.SelectedItem is FlmFamily f) ShowFlmFamily(f);
        };
        hfVariants.DrawItem += DrawHfVariant;
        hfVariants.SelectedIndexChanged += (_, _) => CheckHfButton();
        foreach (ComboBox c in new[] { hfPlacement, hfContext, hfMmproj }) c.SelectedIndexChanged += (_, _) => hfVariants.Invalidate();
        hfVariants.SelectedIndexChanged += (_, _) => HfVariantChanged();
        hfPlacement.SelectedIndexChanged += (_, _) => HfVariantChanged();
        hfContext.SelectedIndexChanged += (_, _) => { if (hfBasalt) BasaltVariantChanged(); };
        hfLoad.Click += async (_, _) => await HfDownloadAsync();
        hfCancel.Click += (_, _) => { if (download != null) download.Cancel(); else if (current != null) Display(current); };
        hfLink.LinkClicked += (_, _) => { if (hfLink.Tag is string u) Open(u); };

        clock.Tick += async (_, _) => await LiveAsync();
        Shown += async (_, _) =>
        {
            Dwm.TitleBar(Handle);
            AdjustWidths();
            SwitchTabLook();
            await LiveAsync();
            await LoadListAsync();
            clock.Start();
        };
    }

    // ================================================================== Aufbau-Helfer

    /// <summary>Umbruchbreite der Texte auf den Seiten „Hugging Face“ und „Engine fehlt“ (die Detailseite hat ein festes Raster).</summary>
    private void AdjustWidths()
    {
        int w = Math.Max(S(300), right.ClientSize.Width - right.Padding.Horizontal - S(4));
        foreach (Control c in new Control[] { hfDescription, hfTitle, hfChips, hfInfo, hfStatus, missingText })
            c.MaximumSize = new Size(w, 0);
    }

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
                layers.Value = Math.Clamp(ideal.Placement == Placement.Mixed ? ideal.GpuLayers : layerCount > 0 ? layerCount : 99, 0, (int)layers.Maximum);
                cpuMoe.Value = Math.Clamp(ideal.CpuMoe, 0, (int)cpuMoe.Maximum);
            }
            finally { filling = false; }
        }
        FormChanged();
    }

    // ================================================================== Live: Grafikkarte, geladene Modelle

    private async Task LiveAsync()
    {
        GpuInfo? g = await SystemInfo.GpuAsync();
        if (IsDisposed) return;
        bool newTotal = gpu?.VramTotalMb != g?.VramTotalMb;
        gpu = g;
        // Kurz in der Karte „Speicherbedarf“, ausführlich im Tooltip
        gpuText.Text = g == null
            ? (SystemInfo.NvidiaMissing ? Lang.T("images.noNvidiaCard") : "")
            : $"{Regex.Replace(g.Name, @"^(NVIDIA\s+)?(GeForce\s+)?", "")} · {g.VramUsedMb / 1024.0:0.0}/{g.VramTotalMb / 1024.0:0.0} GB · {g.Last} %";
        paramTips.SetToolTip(gpuText, g == null
            ? (SystemInfo.NvidiaMissing ? Lang.T("models.noNvidiaGraphicsCard") : "")
            : Lang.T("models.0Nvram10", g.Name, g.VramUsedMb / 1024.0, g.VramTotalMb / 1024.0, g.Last));

        List<RunningModel>? run = await swap.CurrentAsync();
        var updated = (run ?? new()).Where(m => m.Ready || m.Switching).Select(m => m.Id).ToHashSet();
        if (!updated.SetEquals(loaded) || newTotal)
        {
            loaded = updated;
            list.Invalidate();
            hfVariants.Invalidate();
            if (current is ModelItem mp && detail.Visible) { ShowRunning(mp); ShowEstimate(); }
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
        List<Item> entries;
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
        try { entries = await Task.Run(() => Collect(tab)); }
        catch (Exception ex) { detailStatus.Text = Lang.T("models.configYamlNotReadable") + ex.Message; return; }
        if (IsDisposed || tab != engine) return;   // inzwischen anderer Reiter

        switchingSelection = true;
        list.BeginUpdate();
        list.Items.Clear();
        foreach (Item p in entries) list.Items.Add(p);
        list.EndUpdate();
        int index = entries.FindIndex(p => p is ModelItem m && m.Model.Id == selectedId || p is FileItem d && d.FileName == selectedFile
                                           || p is ExlFolderItem x && x.Folder == selectedFile || p is FlmTagItem t && t.Tag == selectedFile
                                           || p is BasaltFileItem bf && bf.File == selectedFile);
        bool missing = EngineMissing(tab);
        if (index < 0 && !missing) index = entries.FindIndex(p => p is not Header);
        switchingSelection = false;
        lastSelection = -1;
        if (index >= 0) list.SelectedIndex = index;   // löst Anzeigen aus
        else
        {
            switchingSelection = true;
            list.SelectedIndex = -1;
            switchingSelection = false;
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

        var entries = new List<Item>();
        void Group(string title, IEnumerable<Item> entryList)
        {
            var l = entryList.ToList();
            if (l.Count == 0) return;
            entries.Add(new Header { Text = title });
            entries.AddRange(l);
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
                Group(Lang.T("models.notAddedDataModels"), files);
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
                Group(Lang.T("models.notAddedDataModels2"), folders);
                break;
        }
        return entries;
    }

    private void MeasureList(object? sender, MeasureItemEventArgs e)
    {
        e.ItemHeight = e.Index >= 0 && e.Index < list.Items.Count && list.Items[e.Index] is Header ? S(34) : S(50);
    }

    private void DrawList(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= list.Items.Count) return;
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        object item = list.Items[e.Index];
        bool selected = (e.State & DrawItemState.Selected) != 0 && item is not Header;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        using var bold = new Font(Font, FontStyle.Bold);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

        if (item is Header k)
        {
            TextRenderer.DrawText(g, k.Text, small, new Rectangle(r.X + S(10), r.Y + S(12), r.Width - S(20), S(20)), ThemeColors.Accent, tf);
            return;
        }
        int x = r.X + S(14);
        string line1, line2, rightText = "";
        Color rightColor = ThemeColors.Dimmed;
        Color entry = Color.Empty;
        if (item is ModelItem p)
        {
            line1 = ModelBlock.WithoutPrefix(p.Name);   // die Engine zeigt der Reiter
            if (p.AliasOf != null) x += S(16);   // Alias: eingerückt unter seinem Modell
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
                { rightText = $"{tr.VramGb:0.0} GB · {tr.GenTps:0} t/s"; rightColor = ThemeColors.Text; }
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
                { rightText = $"{tr.VramGb:0.0} GB · {tr.GenTps:0} t/s"; rightColor = ThemeColors.Text; }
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
                { rightText = $"{tf2.GenTps:0.0} t/s"; rightColor = ThemeColors.Text; }
                else rightText = Flm.Device(p.FlmTag);
            }
            else if (p.IsBasalt)
            {
                var parts = new List<string> { p.BasaltFile is string bfile ? Path.GetFileNameWithoutExtension(bfile) : "?" };
                if (p.B?.Vision == true && p.Block != null && ModelBlock.ReadVision(p.Block)) parts.Add(Lang.T("models.image"));
                if (p.FileMissing) parts.Add(Lang.T("models.fileMissing"));
                line2 = string.Join(" · ", parts);
                if (p.Block != null && TestFor(p.Model.Id, "Basalt", LlamaSettings.CmdText(p.Block)) is { } tb)
                { rightText = $"{tb.VramGb:0.0} GB · {tb.GenTps:0} t/s"; rightColor = ThemeColors.Text; }
            }
            else
            {
                line2 = p.Model.Kind + (p.Model.StrataPreset != null ? $" · Preset {p.Model.StrataPreset}" : "");
                if (p.Block != null && TestFor(p.Model.Id, "Strata", LlamaSettings.CmdText(p.Block)) is { } ts)
                { rightText = $"{ts.VramGb:0.0} GB · {ts.GenTps:0} t/s"; rightColor = ThemeColors.Text; }
            }
            if (p.AliasOf != null) line2 = "Alias · " + line2;
            if (loaded.Contains(p.Model.Id)) entry = ThemeColors.Green;
            if (p.FileMissing || p.MmprojMissing || (p.E != null && p.E.VisionMeta && p.E.MmprojPath == null)) entry = ThemeColors.Red;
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
        if (entry != Color.Empty)
        {
            using var b = new SolidBrush(entry);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(b, r.X + S(4), r.Y + S(11), S(6), S(6));
        }
        int rightWidth = rightText.Length > 0 ? TextRenderer.MeasureText(rightText, small).Width + S(10) : 0;
        TextRenderer.DrawText(g, line1, bold, new Rectangle(x, r.Y + S(6), r.Width - x - rightWidth - S(6), S(22)), ThemeColors.Text, tf);
        TextRenderer.DrawText(g, line2, small, new Rectangle(x, r.Y + S(27), r.Width - x - S(10), S(20)), ThemeColors.Dimmed, tf);
        if (rightText.Length > 0)
            TextRenderer.DrawText(g, rightText, small, new Rectangle(r.Right - rightWidth - S(6), r.Y + S(8), rightWidth, S(20)), rightColor, tf | TextFormatFlags.Right);
    }

    private void SelectionChanged()
    {
        if (switchingSelection) return;
        int i = list.SelectedIndex;
        if (i < 0 || i >= list.Items.Count) return;
        if (list.Items[i] is Header)
        {
            switchingSelection = true;
            list.SelectedIndex = lastSelection >= 0 && lastSelection < list.Items.Count ? lastSelection : -1;
            switchingSelection = false;
            return;
        }
        if (changed && detail.Visible && i != lastSelection &&
            MessageBox.Show(this, Lang.T("images.theChangesAreNot"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            switchingSelection = true;
            list.SelectedIndex = lastSelection;
            switchingSelection = false;
            return;
        }
        lastSelection = i;
        Display((Item)list.Items[i]);
    }

    // ================================================================== Detail anzeigen

    /// <summary>Modell anzeigen; währenddessen wird nicht gezeichnet – es flackert nichts und nichts springt.</summary>
    private void Display(Item p)
    {
        Freeze();
        try { DisplayCore(p); }
        finally { Thaw(); }
    }

    private void DisplayCore(Item p)
    {
        current = p;
        hf.Visible = missingPanel.Visible = false;
        detail.Visible = true;
        filling = true;
        try
        {
            detailStatus.Text = "";
            detailStatus.ForeColor = ThemeColors.Dimmed;
            capabilities.Controls.Clear();
            sourceLink.Visible = false;
            hfRow.Text = "";
            hfRow.Visible = false;
            mmprojLoad.Visible = false;
            otherText.Visible = false;
            sEdited = null;
            paramsAvailable = false;
            alias.Visible = p is ModelItem { Model.Kind: "llama.cpp" or "Strata" or "exllamav3" or "FastFlowLM" or "Basalt" };
            alias.Enabled = true;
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
                capabilities.Controls.Add(Chip("Text", ThemeColors.Text));
                capabilities.Controls.Add(image ? Chip(Lang.T("models.image2"), ThemeColors.Green, Lang.T("models.markedAsImageCapable")) : Chip(Lang.T("models.noImage"), ThemeColors.Dimmed));
                bool strata = m.Model.Kind == "Strata";
                Warn(strata
                    ? Lang.T("models.strataSetsPlacementAnd") +
                      Lang.T("models.removingAlsoDeletesThe")
                    : Lang.T("models.thisModelIsNot"), ThemeColors.Dimmed);
                activeForm = infoArea;
                ShowIdentity(2);
                sName.ReadOnly = !strata;
                if (!strata) sName.Text = m.Name;
                otherText.Text = Lang.T("models.thereAreNoSettings");
                otherText.Visible = !strata;
                // Speicherbedarf: Strata verwaltet Platzierung und Speicher selbst
                bar.Visible = fit.Visible = false;
                vramText.Top = S(44);
                vramText.Text = strata
                    ? Lang.T("models.strataManagesMemoryAnd")
                    : Lang.T("models.noEstimateForThis");
                measure.Visible = strata;
                save.Visible = discard.Visible = strata;
                save.Text = Lang.T("images.save");
                save.Enabled = discard.Enabled = false;
                infoId.Text = m.Model.Id;
                foreach (Control c in strataRows) c.Visible = strata;
                if (strata) FillStrata(m);
                ShowStrataInfo(m, strata);
                remove.Text = Lang.T("images.remove");
                changed = false;
                ApplyTab();
                ShowTests();
                LayoutSourceLine();
                return;
            }

            activeForm = settingsArea;
            ShowIdentity(0);
            bar.Visible = true;
            vramText.Top = S(190);
            save.Visible = discard.Visible = true;
            tune.Visible = false;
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
                save.Text = Lang.T("images.save");
                measure.Visible = true;
                remove.Text = Lang.T("images.remove");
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
                save.Text = Lang.T("models.add");
                measure.Visible = false;
                remove.Text = Lang.T("models.deleteFile");
            }

            ShowCapabilities(info, edited, origin);
            FillForm(edited, info);
            FillParams(edited.Params, info?.Sampling.Count > 0 || origin != null);
            changed = p is FileItem;
            save.Enabled = changed;
            discard.Enabled = false;
            if (origin != null) _ = LoadHfRowAsync(origin, p);
        }
        finally { filling = false; }
        ApplyTab();
        ShowEstimate();
        ShowTests();
        CheckWarnings();
        LayoutSourceLine();
        ClearMarker(right);
    }

    /// <summary>Angaben eines Strata-Presets (aus „strata launch --list-presets“) als Chips und Tabelle; liest die Presets bei Bedarf.</summary>
    private void ShowStrataInfo(ModelItem m, bool strata)
    {
        infoTable.Controls.Clear();
        infoTable.RowCount = 0;
        infoSection.Visible = infoTable.Visible = strata;
        tune.Visible = strata && m.Model.StrataPreset != null && Setup.StrataPresent();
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
        if (p.Context is int k) capabilities.Controls.Add(Chip(Lang.T("models.contextK", k / 1024), ThemeColors.Dimmed));
        if (!string.IsNullOrWhiteSpace(p.Drafting)) capabilities.Controls.Add(Chip("Drafting " + p.Drafting, ThemeColors.Blue, Lang.T("models.speculativeDecodingASmall")));
        capabilities.Controls.Add(p.TunedPreset != null
            ? Chip(Lang.T("models.optimizedCheck"), ThemeColors.Green, Lang.T("models.strataHasSearchedThe"))
            : Chip(Lang.T("models.notOptimized"), ThemeColors.Yellow, Lang.T("models.withOptimizeStrataSearches")));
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
        int row = infoTable.RowCount++;
        infoTable.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, S(3), S(14), S(3)) }, 0, row);
        infoTable.Controls.Add(new Label { Text = value, AutoSize = true, ForeColor = ThemeColors.Text, UseMnemonic = false, Margin = new Padding(0, S(3), 0, S(3)) }, 1, row);
    }

    /// <summary>„2026-12-05 11:21:21.45“ bzw. „2026-11-29“ → „05.12.2026 11:21“ bzw. „29.11.2026“.</summary>
    private static string Date(string text) =>
        DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime d)
            ? (d.TimeOfDay == TimeSpan.Zero ? d.ToString("dd.MM.yyyy") : d.ToString("dd.MM.yyyy HH:mm"))
            : text;

    private async Task ReloadStrataAsync(ModelItem m)
    {
        await Strata.ReadAsync();
        if (!IsDisposed && current == m) Display(m);
    }

    /// <summary>Strata-Preset optimieren (strata tune auto): vorher alle Modelle entladen, läuft im Konsolenfenster.</summary>
    private async Task TuneAsync()
    {
        if (current is not ModelItem { Model.StrataPreset: string preset } m) return;
        var quick = new TaskDialogButton(Lang.T("models.fastApprox20Minutes"));
        var thorough = new TaskDialogButton(Lang.T("models.thoroughUpTo2"));
        var page = new TaskDialogPage
        {
            Caption = Lang.T("models.optimizeStrata"),
            Heading = Lang.T("models.optimizePreset0", preset),
            Text = Lang.T("models.strataMeasuresTheCurrent") +
                   Lang.T("models.optimizationOfThePreset") +
                   Lang.T("models.allModelsAreUnloaded") +
                   Lang.T("models.doNotCreateImages"),
            Buttons = { quick, thorough, TaskDialogButton.Cancel },
            DefaultButton = quick,
        };
        TaskDialogButton answer = TaskDialog.ShowDialog(this, page);
        if (answer != quick && answer != thorough) return;
        tune.Enabled = remove.Enabled = false;
        try
        {
            Status(Lang.T("models.unloadingAllModels"), ThemeColors.Yellow);
            await swap.UnloadAsync();
            Status(Lang.T("models.optimizationRunningInThe"), ThemeColors.Yellow);
            await Strata.TuneAsync(preset, answer == thorough);
            if (!IsDisposed && current == m) Display(m);
            Status(Lang.T("models.optimizationFinishedTheResult"), ThemeColors.Green);
        }
        catch (Exception ex) { Status(Lang.T("models.optimize") + ex.Message, ThemeColors.Red); }
        finally { if (!IsDisposed) tune.Enabled = remove.Enabled = true; }
    }

    private void ShowCapabilities(GgufInfo? info, LlamaSettings e, string? origin)
    {
        capabilities.Controls.Clear();
        capabilities.Controls.Add(Chip("Text", ThemeColors.Text));
        GgufInfo? mm = e.MmprojFile is string f && File.Exists(f) ? Gguf.Read(f) : null;
        if (mm?.HasImage == true)
        {
            capabilities.Controls.Add(Chip(Lang.T("models.image2"), ThemeColors.Green, Lang.T("models.mmprojFileWithImage")));
            capabilities.Controls.Add(e.VideoMeta ? Chip(Lang.T("models.video2"), ThemeColors.Green, Lang.T("models.videoTip"))
                              : Chip(Lang.T("models.noVideo"), ThemeColors.Dimmed, Lang.T("models.noVideoTip")));
        }
        else capabilities.Controls.Add(Chip(Lang.T("models.noImage"), ThemeColors.Dimmed, Lang.T("models.withoutAnMmprojFile")));
        if (mm?.HasAudio == true) capabilities.Controls.Add(Chip(Lang.T("models.audio2"), ThemeColors.Green, Lang.T("models.audioTip")));
        if (info != null)
        {
            if (info.CanUseTools) capabilities.Controls.Add(Chip(Lang.T("models.tools"), ThemeColors.Blue, Lang.T("models.chatTemplateSupportsTool")));
            if (info.CanThink) capabilities.Controls.Add(Chip(Lang.T("models.thinking"), ThemeColors.Blue, Lang.T("models.chatTemplateHasA")));
            if (info.IsMoe) capabilities.Controls.Add(Chip(Lang.T("models.moeExperts", info.ExpertsActive, info.Experts), ThemeColors.Yellow, Lang.T("models.mixtureOfExpertsMany")));
            if (info.ParameterText is string pt) capabilities.Controls.Add(Chip(pt + Lang.T("models.parametersSuffix"), ThemeColors.Text));
            string quant = QuantFromName(e.ModelFile) ?? info.Quantization;
            if (quant.Length > 0) capabilities.Controls.Add(Chip(quant, ThemeColors.Text, Lang.T("models.quantizationFromTheFile")));
            capabilities.Controls.Add(Chip(info.Architecture, ThemeColors.Dimmed, Lang.T("models.architecture")));
            if (info.Layers > 0) capabilities.Controls.Add(Chip(Lang.T("models.layersCount", info.Layers), ThemeColors.Dimmed));
            if (info.ContextTrained > 0) capabilities.Controls.Add(Chip(Lang.T("models.maxContext", info.ContextTrained / 1024), ThemeColors.Dimmed, Lang.T("models.trainedContextLength")));
        }
        if (origin != null)
        {
            sourceLink.Text = "Hugging Face: " + origin;
            sourceLink.Tag = "https://huggingface.co/" + origin;
            sourceLink.Visible = true;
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
            if (current != purpose || IsDisposed) return;
            hfRow.Text = $"{m.TaskText}" + (m.License != null ? Lang.T("models.license", m.License) : "") + (m.Base != null ? Lang.T("models.base", m.Base) : "") +
                           $"  ·  ↓ {HuggingFace.Number(m.Downloads)}  ·  ♥ {HuggingFace.Number(m.Likes)}";
            hfRow.Visible = true;
            LayoutSourceLine();
            CheckWarnings();
        }
        catch { }
    }

    private void FillForm(LlamaSettings e, GgufInfo? info)
    {
        name.Text = ModelBlock.WithoutPrefix(e.Name);
        placement.Selected = ModeOf(e);
        int n = info?.Layers ?? 0;
        layers.Maximum = n > 0 ? n : 999;
        layers.Value = Math.Clamp(e.Placement == Placement.Mixed ? e.GpuLayers : n > 0 ? n : 99, 0, (int)layers.Maximum);
        layerCount = n;
        cpuMoe.Maximum = n > 0 ? n : 999;
        cpuMoe.Value = Math.Clamp(e.CpuMoe, 0, (int)cpuMoe.Maximum);
        moeShown = info?.IsMoe == true || e.CpuMoe > 0;
        moeLabel.Visible = moeHint.Visible = moeShown;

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
        mmproj.SelectedItem = currentMm ?? (object)Lang.T("models.noneTextOnly");
        FitWidth(mmproj, 300);
        mmprojLoad.Left = mmproj.Right + S(8);
        FillLora(e);
        AdjustVisibility();
    }

    private void AdjustVisibility()
    {
        bool hybrid = placement.Selected == 1, cpu = placement.Selected == 2;
        // Nicht einstellbare Werte als Text statt als gesperrtes Feld; einstellbar nur bei RAM + VRAM
        layers.Visible = hybrid;
        layersHint.Text = hybrid ? (layerCount > 0 ? Lang.T("models.of0", layerCount) : "")
            : cpu ? Lang.T("models.noneRunsFullyOn")
            : layerCount > 0 ? Lang.T("models.all0", layerCount) : Lang.T("models.all");
        layersHint.ForeColor = hybrid ? ThemeColors.Dimmed : ThemeColors.Text;
        layersHint.SetBounds(S(hybrid ? GField + 72 : GField), layersHint.Top, S(GCol2Label - 8 - (hybrid ? GField + 72 : GField)), layersHint.Height);
        cpuMoe.Visible = hybrid && moeShown;
        moeHint.Text = hybrid ? Lang.T("models.layers") : cpu ? Lang.T("models.notApplicableRunsFully") : Lang.T("models.noneEverythingInVram");
        moeHint.ForeColor = hybrid ? ThemeColors.Dimmed : ThemeColors.Text;
        moeHint.SetBounds(S(hybrid ? GCol2Field + 72 : GCol2Field), moeHint.Top, S(GInner + 14 - (hybrid ? GCol2Field + 72 : GCol2Field)), moeHint.Height);
        flash.Enabled = true;
    }

    /// <summary>Formular → bearbeitet; dann Schätzung und Warnungen neu.</summary>
    private void FormChanged()
    {
        if (filling || edited == null) return;
        LlamaSettings e = edited;
        e.Name = ModelBlock.WithPrefix("llama.cpp", name.Text);
        // Betriebsart → Platzierung: RAM + VRAM mit allen Schichten auf der GPU = Gpu mit MoE-Experten im RAM, sonst Gemischt
        int ngl = (int)layers.Value;
        bool allLayers = layerCount > 0 ? ngl >= layerCount : ngl >= 99;
        e.CpuMoe = placement.Selected == 1 ? (int)cpuMoe.Value : 0;
        e.Placement = placement.Selected switch { 0 => Placement.Gpu, 2 => Placement.Cpu, _ => allLayers ? Placement.Gpu : Placement.Mixed };
        e.GpuLayers = ngl;
        if (ReadContext(context.Text) is int k) e.Context = k;
        if (cacheType.SelectedIndex is >= 0 and < 3) e.CacheK = e.CacheV = LlamaSettings.CacheTypes[cacheType.SelectedIndex];
        e.FlashAttn = flash.SelectedIndex switch { 0 => "on", 1 => "off", _ => "auto" };
        e.Threads = (int)threads.Value;
        e.Ttl = (int)ttl.Value * 60;
        e.More = LlamaSettings.Words(additional.Text);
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
        save.Enabled = true;
        discard.Enabled = current is ModelItem;
        alias.Enabled = false;   // Alias kopiert den gespeicherten Stand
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

    private (string Text, Color Color) Rating(long gpuBytes)
    {
        long budget = Budget;
        if (budget <= 0) return ("", ThemeColors.Dimmed);
        if (gpuBytes <= budget * 0.92) return (Lang.T("fit.good"), ThemeColors.Green);
        if (gpuBytes <= budget + Reserve) return (Lang.T("fit.tight"), ThemeColors.Yellow);   // passt nur, wenn sonst kaum etwas die Grafikkarte nutzt
        return (Lang.T("models.tooLarge"), ThemeColors.Red);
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
            fit.Visible = false;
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
        fit.Visible = budget > 0 && e.Placement != Placement.Cpu && s.Gpu > budget;
    }

    private void CheckWarnings()
    {
        if (edited == null) return;
        LlamaSettings e = edited;
        var w = new List<string>();
        Color color = ThemeColors.Yellow;
        mmprojLoad.Visible = false;
        if (current is ModelItem { FileMissing: true }) { w.Add(Lang.T("models.theModelFileIs", e.ModelFile)); color = ThemeColors.Red; }
        if (e.MmprojFile is string mf && !File.Exists(mf)) { w.Add(Lang.T("models.theMmprojFileIs", Path.GetFileName(mf))); color = ThemeColors.Red; }
        if (LoraWarning(e) is string loraText) { w.Add(loraText); color = ThemeColors.Red; }
        if (current is ModelItem mp && mp.E != null && mp.E.VisionMeta && mp.E.MmprojPath == null && !changed)
        {
            w.Add(Lang.T("models.markedAsImageCapable2"));
            color = ThemeColors.Red;
            save.Enabled = true;
        }
        if (current is ModelItem mp3 && mp3.E != null && mp3.E.MmprojPath != null && !mp3.E.VisionMeta && !changed
            && !LlamaModels.AudioOnly(mp3.E.MmprojFile))
        {
            w.Add(Lang.T("models.hasAnMmprojFile"));
            save.Enabled = true;
        }
        string? repo = current is ModelItem m2 ? m2.Origin : null;
        if (e.MmprojPath == null && repo != null && hfCache.TryGetValue(repo, out HfModel? hm) && hm.Image)
        {
            w.Add(Lang.T("models.accordingToHuggingFace"));
            mmprojLoad.Visible = true;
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
    private void Warn(string? text, Color color)
    {
        warning.Text = text?.Replace("\n", "  ·  ") ?? "";
        warning.ForeColor = color;
        paramTips.SetToolTip(warning, text ?? "");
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
        if (ModelBlock.WithoutPrefix(e.Name).Length == 0) { Status(Lang.T("models.pleaseEnterAName"), ThemeColors.Red); return; }
        if (!ParamsValid()) return;
        if (ReadContext(context.Text) == null) { Status(Lang.T("models.pleaseEnterTheContext"), ThemeColors.Red); return; }
        save.Enabled = false;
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
                    && MessageBox.Show(this, Lang.T("models.0IsAlreadyAdded", d.FileName), Text,
                                       MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
                id = LlamaModels.AddEntry(LlamaModels.SuggestId(d.FileName), e, d.FileName, null);
            }
            changed = false;
            Status(Lang.T("models.savedLlamaSwapRestarts"), ThemeColors.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            if (restarted) Status(Lang.T("models.savedLlamaSwapHas"), ThemeColors.Green);
            else Status(Lang.T("models.saved") + RestartDeferred, ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); save.Enabled = true; }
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
        finally { if (!IsDisposed) clock.Start(); }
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
        return files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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
            if (MessageBox.Show(this, Lang.T("images.move01To", string.Join(", ", parts.Select(Path.GetFileName)), Gb(d.Size)), Text,
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try { foreach (string f in parts) ToRecycleBin(f); }
            catch (Exception ex) { Status(ex.Message, ThemeColors.Red); return; }
            current = null;
            changed = false;
            await LoadListAsync();
            return;
        }
        if (current is not ModelItem mp) return;
        ConfigFile.Model m = mp.Model;
        List<string>? aliases = AskAliases(mp);
        if (aliases == null) return;
        var ids = new List<string> { m.Id };
        ids.AddRange(aliases);
        List<string> files = m.Kind == "llama.cpp" ? OwnFiles(m, aliases) : new();
        // Strata-Preset nur löschen, wenn kein verbleibender Eintrag (Alias) es noch nutzt
        bool deletePreset = m.Kind == "Strata" && m.StrataPreset != null
            && !ConfigFile.Models().Any(o => !ids.Contains(o.Id) && string.Equals(o.StrataPreset, m.StrataPreset, StringComparison.OrdinalIgnoreCase));
        DialogResult response;
        if (files.Count > 0)
            response = MessageBox.Show(this,
                Lang.T("models.remove01From", mp.Name, m.Id) +
                string.Join("\n", files.Select(f => "  • " + Path.GetFileName(f))) + $"\n({Gb(files.Sum(f => new FileInfo(f).Length))})\n\n" +
                Lang.T("models.yesEntryAndFiles"), Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
        else
            response = MessageBox.Show(this, Lang.T("models.reallyRemove01", mp.Name, m.Id) +
                (deletePreset ? Lang.T("models.nNtheStrataPreset", m.StrataPreset) : ""),
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK ? DialogResult.No : DialogResult.Cancel;
        if (response == DialogResult.Cancel) return;
        remove.Enabled = false;
        try
        {
            if (deletePreset && Setup.StrataPresent())
            {
                Status(Lang.T("models.deletingStrataPreset"), ThemeColors.Yellow);
                if (!await Strata.DeletePresetAsync(m.StrataPreset!))
                    throw new Exception(Lang.T("models.strataPreset0Could", m.StrataPreset));
            }
            foreach (string id in ids.Where(loaded.Contains)) await swap.UnloadAsync(id);
            ConfigFile.Remove(ids);
            foreach (string id in ids) ModelTests.Forget(id);
            if (response == DialogResult.Yes) foreach (string f in files) ToRecycleBin(f);
            else if (files.Count > 0) ManagerLog.Event($"Dateien bleiben (nur Eintrag entfernt): {string.Join(", ", files)}");
            current = null;
            changed = false;
            Status(Lang.T("models.removedLlamaSwapRestarts"), ThemeColors.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync();
            Status(Lang.T("models.removedId", m.Id) + (aliases.Count > 0 ? Lang.T("models.with0AliasEs", aliases.Count) : "") + (response == DialogResult.Yes && files.Count > 0 ? Lang.T("models.0FileSIn", files.Count) : ".") + (restarted ? "" : RestartDeferred), restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); }
        finally { remove.Enabled = true; }
    }

    private void Status(string text, Color color)
    {
        if (IsDisposed) return;
        detailStatus.Text = text;
        detailStatus.ForeColor = color;
    }

    // ================================================================== Datei wählen, mmproj nachladen

    private async Task ChooseFileAsync()
    {
        using var d = new OpenFileDialog
        {
            Title = Lang.T("models.chooseGgufFile"), Filter = Lang.T("models.ggufModelGgufGguf"),
            InitialDirectory = Directory.Exists(Paths.Downloads) ? Paths.Downloads : Paths.Root,
        };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        // Liegt die Datei schon im Modellordner (auch in einem Unterordner), bleibt sie dort; sonst in einen eigenen Ordner
        string full = Path.GetFullPath(d.FileName);
        bool inside = full.StartsWith(LlamaModels.ModelFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        string f = inside ? LlamaModels.Rel(full) : LlamaModels.RelPath(Path.GetFileName(full));
        if (!inside)
        {
            string target = LlamaModels.Full(f);
            if (File.Exists(target)) { MessageBox.Show(this, Lang.T("models.dataModelsLlamaCpp", f), Text); return; }
            if (MessageBox.Show(this, Lang.T("models.move0ToData", Path.GetFileName(full), LlamaModels.FolderOf(full)), Text,
                                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Status(Lang.T("models.movingToDataModels"), ThemeColors.Yellow);
            try { await Task.Run(() => File.Move(full, target, false)); }
            catch (Exception ex) { Status(ex.Message, ThemeColors.Red); return; }
        }
        if (f.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
        {
            Status(Lang.T("models.0IsAnImage", f), ThemeColors.Green);
            if (current != null) Display(current);
            return;
        }
        if (Lora.IsLora(f))
        {
            Status(Lang.T("lora.fileIsLora", f), ThemeColors.Green);
            if (current != null) Display(current);
            return;
        }
        await LoadListAsync(selectedFile: f);
    }

    private async Task LoadMmprojLaterAsync()
    {
        if (current is not ModelItem mp || mp.Origin == null || mp.E == null) return;
        string repo = mp.Origin;
        mmprojLoad.Enabled = false;
        download = new CancellationTokenSource();
        try
        {
            Status(Lang.T("models.searchingMmprojIn") + repo + " …", ThemeColors.Yellow);
            (_, List<GgufVariant> proj) = await LlamaModels.FilesAsync(repo, download.Token);
            if (proj.Count == 0) { Status(Lang.T("models.theRepoHasNo"), ThemeColors.Red); return; }
            GgufVariant p = proj.FirstOrDefault(m => m.Label.Contains("F16", StringComparison.OrdinalIgnoreCase)) ?? proj[0];
            // in den Ordner des Modells (alte Ablage ohne Ordner: wie bisher mit Modellnamen davor)
            string modelRel = LlamaModels.RelOfCmd(mp.E.ModelPath);
            string modelDir = Path.GetDirectoryName(Paths.Native(modelRel))?.Replace('\\', '/') ?? "";
            string target = modelDir.Length > 0 ? modelDir + "/" + Path.GetFileName(p.FirstFile)
                                                : LlamaModels.SuggestId(modelRel) + "-" + p.FirstFile;
            await LlamaModels.LoadAsync(repo, p.FilePaths, _ => target, new Progress<(string Text, double Share)>(x => Status(x.Text, ThemeColors.Yellow)), download.Token);
            filling = true;
            try
            {
                if (!mmproj.Items.Contains(target)) mmproj.Items.Add(target);
                mmproj.SelectedItem = target;
            }
            finally { filling = false; }
            FormChanged();
            Status(Lang.T("models.0LoadedAndSelected", target), ThemeColors.Green);
        }
        catch (OperationCanceledException) { Status(Lang.T("images.cancelled"), ThemeColors.Red); }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); }
        finally { download?.Dispose(); download = null; mmprojLoad.Enabled = true; }
    }

    // ================================================================== Hugging Face

    private void ShowHf()
    {
        if (changed && detail.Visible && current is ModelItem &&
            MessageBox.Show(this, Lang.T("images.theChangesAreNot"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        changed = false;
        detail.Visible = missingPanel.Visible = false;
        if (engine == Engine.Flm) PrepareFlm();
        else if (engine == Engine.Basalt) PrepareBasalt();
        else PrepareHf(engine == Engine.Exl);
        hf.Visible = true;
        switchingSelection = true;
        list.SelectedIndex = -1;
        lastSelection = -1;
        switchingSelection = false;
        hfSearch.Focus();
        if (hfFlm && Flm.Catalog == null) _ = LoadFlmCatalogAsync();
        if (hfBasalt && hfResults.Items.Count == 0) _ = HfSearchAsync();
    }

    private async Task HfSearchAsync()
    {
        string t = hfSearch.Text.Trim();
        if (hfFlm) { FillFlmFamilies(t); return; }
        // leer: alle Repos, sortiert wie in der Auswahl (Downloads, Likes, Neueste, Trends)
        hfCts?.Cancel();
        hfCts = new CancellationTokenSource();
        CancellationToken ct = hfCts.Token;
        hfResults.Items.Clear();
        try
        {
            if (t.Contains('/') && LlamaModels.RepoFrom(t) is string repo)
            {
                var m = new HfModel { Id = repo };
                hfResults.Items.Add(m);
                hfResults.SelectedIndex = 0;
                return;
            }
            HfReport(Lang.T("models.searching"), ThemeColors.Yellow);
            string sort = hfSort.SelectedIndex switch { 1 => "likes", 2 => "lastModified", 3 => "trendingScore", _ => "downloads" };
            List<HfModel> list = await HuggingFace.SearchAsync(t, sort, ct, hfBasalt ? "basalt" : hfExl ? "exl3" : "gguf",
                                                             hfOnlyImage.Checked, !hfExl && hfOnlyVideo.Checked,
                                                             !hfExl && !hfBasalt && hfOnlyAudio.Checked);
            if (ct.IsCancellationRequested) return;
            foreach (HfModel m in list) hfResults.Items.Add(m);
            HfReport(list.Count == 0 ? Lang.T("images.nothingFound") : Lang.T("models.0ReposPickOne", list.Count), list.Count == 0 ? ThemeColors.Red : ThemeColors.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HfReport(Lang.T("images.searchFailed") + ex.Message, ThemeColors.Red); }
    }

    private void DrawHfResult(object? sender, DrawItemEventArgs e)
    {
        if (e.Index >= 0 && hfResults.Items[e.Index] is FlmFamily ff) { DrawFlmFamily(e, ff); return; }
        if (e.Index < 0 || hfResults.Items[e.Index] is not HfModel m) return;
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        using var bold = new Font(Font, FontStyle.Bold);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        string kind = m.HasAudio == true && m.MmprojImage == false ? Lang.T("models.audioText")
                      : m.PipelineTask == null && m.Family?.Vision != true ? "" : !m.Image ? m.TaskText : m.Video ? Lang.T("models.imageVideoText") : Lang.T("models.imageText");
        if (m.HasAudio == true && m.MmprojImage != false) kind = (kind.Length > 0 ? kind + " + " : "") + Lang.T("models.audio");
        TextRenderer.DrawText(g, m.Id, bold, new Rectangle(r.X + S(10), r.Y + S(4), r.Width - S(210), S(20)), ThemeColors.Text, tf);
        if (kind.Length > 0)
            TextRenderer.DrawText(g, kind, small, new Rectangle(r.Right - S(195), r.Y + S(5), S(185), S(20)), m.Image ? ThemeColors.Green : ThemeColors.Dimmed, tf | TextFormatFlags.Right);
        var parts = new List<string>();
        if (m.Parameter > 0) parts.Add(Gguf.ParameterText(m.Parameter) + Lang.T("models.parametersSuffix"));
        if (m.Architecture != null) parts.Add(m.Architecture);
        else if (m.Family != null) parts.Add(m.Family.Name);
        if (m.Downloads > 0) parts.Add("↓ " + HuggingFace.Number(m.Downloads));
        if (m.Likes > 0) parts.Add("♥ " + HuggingFace.Number(m.Likes));
        if (m.MarkChanged is DateTime d) parts.Add(d.ToString("dd.MM.yyyy"));
        TextRenderer.DrawText(g, string.Join("  ·  ", parts), small, new Rectangle(r.X + S(10), r.Y + S(23), r.Width - S(20), S(18)), ThemeColors.Dimmed, tf);
    }

    private async Task ShowHfRepoAsync(HfModel selection)
    {
        hfCts?.Cancel();
        hfCts = new CancellationTokenSource();
        CancellationToken ct = hfCts.Token;
        hfModel = null;
        hfHeader = null;
        hfVariants.Items.Clear();
        hfMmproj.Items.Clear();
        hfChips.Controls.Clear();
        hfTitle.Text = selection.Id;
        hfInfo.Text = "";
        hfLink.Tag = "https://huggingface.co/" + selection.Id;
        hfLink.Text = Lang.T("models.openOnHuggingFace");
        hfLink.Visible = true;
        CheckHfButton();
        HfReport(Lang.T("models.loadingDetailsAndFile"), ThemeColors.Yellow);
        try
        {
            Task<HfModel> infoT = HuggingFace.InfoAsync(selection.Id, ct);
            Task<(List<GgufVariant> Models, List<GgufVariant> Mmproj)> filesT = LlamaModels.FilesAsync(selection.Id, ct);
            HfModel m;
            try { m = await infoT; } catch (Exception ex) when (ex is not OperationCanceledException) { m = selection; HfReport(ex.Message, ThemeColors.Red); }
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

            foreach (GgufVariant v in models2) hfVariants.Items.Add(v);
            hfMmproj.Items.Add(Lang.T("models.noneTextOnly"));
            foreach (GgufVariant p in proj) hfMmproj.Items.Add(p);
            int preferred = proj.FindIndex(p => p.Label.Contains("F16", StringComparison.OrdinalIgnoreCase));
            hfMmproj.SelectedIndex = proj.Count == 0 ? 0 : 1 + Math.Max(0, preferred);
            if (models2.Count == 0) { HfReport(Lang.T("models.noGgufModelFiles"), ThemeColors.Red); return; }
            int q4 = models2.FindIndex(v => v.Label.Contains("Q4_K_M", StringComparison.OrdinalIgnoreCase));
            GgufVariant sample = models2[q4 >= 0 ? q4 : models2.Count / 2];
            hfVariants.SelectedItem = sample;

            HfReport(Lang.T("models.readingTheGgufHeader"), ThemeColors.Yellow);
            hfHeader = await HuggingFace.HeaderAsync(m.Id, sample.FilePaths[0], sample.FirstSize, sample.Size, ct);
            if (ct.IsCancellationRequested) return;
            ShowHfChips(m, hfHeader, proj.Count > 0);
            hfVariants.Invalidate();
            // Vorauswahl: größte Variante, die bei gewähltem Kontext ganz auf die GPU passt; sonst (MoE) die größte für RAM + VRAM
            if (Budget > 0 && hfPlacement.SelectedIndex != 2)
            {
                GgufVariant? top = models2.Where(v => HfChecks(v)?[0].Fit == Fitness.Good).OrderByDescending(v => v.Size)
                                             .FirstOrDefault(v => v.Size <= sample.Size * 1.6);
                if (top != null) { hfVariants.SelectedItem = top; hfPlacement.SelectedIndex = 0; }
                else if (hfHeader?.IsMoe == true && models2.Where(v => HfChecks(v)?[1].Fit == Fitness.Good).OrderByDescending(v => v.Size)
                                                            .FirstOrDefault(v => v.Size <= sample.Size * 1.6) is GgufVariant h)
                {
                    hfVariants.SelectedItem = h;
                    hfPlacement.SelectedIndex = 1;
                }
            }
            HfReport(proj.Count > 0 || !m.Image
                ? Lang.T("models.chooseAVariantRight")
                : Lang.T("models.cautionAccordingToHugging"), proj.Count > 0 || !m.Image ? ThemeColors.Dimmed : ThemeColors.Yellow);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HfReport(ex.Message, ThemeColors.Red); }
        CheckHfButton();
    }

    private void ShowHfChips(HfModel m, GgufInfo? header, bool hasMmproj)
    {
        hfChips.Controls.Clear();
        hfChips.Controls.Add(Chip("Text", ThemeColors.Text));
        if (m.Image && hasMmproj)
        {
            hfChips.Controls.Add(Chip(Lang.T("models.image2"), ThemeColors.Green, Lang.T("models.understandsImagesWithThe")));
            hfChips.Controls.Add(m.Video ? Chip(Lang.T("models.video2"), ThemeColors.Green, Lang.T("models.videoHfTip"))
                         : Chip(Lang.T("models.noVideo"), ThemeColors.Dimmed, Lang.T("models.noVideoTip")));
        }
        else if (m.Image) hfChips.Controls.Add(Chip(Lang.T("models.imageMmprojMissingIn"), ThemeColors.Yellow));
        else if (hasMmproj && m.MmprojImage != false) hfChips.Controls.Add(Chip(Lang.T("models.imageMmprojPresent"), ThemeColors.Green));
        else hfChips.Controls.Add(Chip(Lang.T("models.noImage"), ThemeColors.Dimmed));
        if (m.HasAudio == true) hfChips.Controls.Add(Chip(Lang.T("models.audio2"), ThemeColors.Green, Lang.T("models.audioTip")));
        if (m.Tools || header?.CanUseTools == true) hfChips.Controls.Add(Chip(Lang.T("models.tools"), ThemeColors.Blue));
        if (m.Thinking || header?.CanThink == true) hfChips.Controls.Add(Chip(Lang.T("models.thinking"), ThemeColors.Blue));
        if (header?.IsMoe == true) hfChips.Controls.Add(Chip(Lang.T("models.moeExperts", header.ExpertsActive, header.Experts), ThemeColors.Yellow));
        if (m.Parameter > 0) hfChips.Controls.Add(Chip(Gguf.ParameterText(m.Parameter) + Lang.T("models.parametersSuffix"), ThemeColors.Text));
        if (m.Architecture != null) hfChips.Controls.Add(Chip(m.Architecture, ThemeColors.Dimmed));
        if (header?.Layers > 0) hfChips.Controls.Add(Chip(Lang.T("models.layersCount", header.Layers), ThemeColors.Dimmed));
        int ctx = header?.ContextTrained > 0 ? header.ContextTrained : m.Context;
        if (ctx > 0) hfChips.Controls.Add(Chip(Lang.T("models.maxContext", ctx / 1024), ThemeColors.Dimmed));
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

    private void DrawHfVariant(object? sender, DrawItemEventArgs e)
    {
        if (e.Index >= 0 && hfVariants.Items[e.Index] is Exl3Variant xv) { DrawHfExlVariant(e, xv); return; }
        if (e.Index >= 0 && hfVariants.Items[e.Index] is FlmModel fv) { DrawFlmVariant(e, fv); return; }
        if (e.Index >= 0 && hfVariants.Items[e.Index] is BasaltPack bp) { DrawBasaltVariant(e, bp); return; }
        if (e.Index < 0 || hfVariants.Items[e.Index] is not GgufVariant v) return;
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
        bool exists = File.Exists(LlamaModels.Full(LlamaModels.RelPath(v.FirstFile))) || File.Exists(LlamaModels.Full(Path.GetFileName(v.FirstFile)));
        // Nur CPU: eine Spalte (RAM); sonst zwei Spalten – nur VRAM und RAM + VRAM (wie bei exllamav3)
        bool cpu = hfPlacement.SelectedIndex == 2;
        int cols = cpu ? S(260) : S(460);
        TextRenderer.DrawText(g, v.Label + (exists ? Lang.T("models.alreadyLoaded") : ""), Font, new Rectangle(r.X + S(10), r.Y, r.Width - cols - S(150), r.Height), ThemeColors.Text, tf);
        TextRenderer.DrawText(g, Gb(v.Size) + (v.FilePaths.Count > 1 ? Lang.T("models.partsCount", v.FilePaths.Count) : ""), Font,
                              new Rectangle(r.Right - cols - S(140), r.Y, S(130), r.Height), ThemeColors.Dimmed, tf | TextFormatFlags.Right);
        if (HfChecks(v) is not ModeCheck[] c)
        {
            TextRenderer.DrawText(g, hfHeader == null ? "…" : "", Font, new Rectangle(r.Right - S(210), r.Y, S(200), r.Height), ThemeColors.Dimmed, tf | TextFormatFlags.Right);
            return;
        }
        if (cpu)
        {
            ModeCheck k = c[2];
            string ct = $"RAM ≈ {Gb(k.Use.Ram)}  {(k.Fit == Fitness.Bad ? "✗" : "~")} {k.Text}";
            TextRenderer.DrawText(g, ct, Font, new Rectangle(r.Right - cols, r.Y, cols - S(10), r.Height), PlacementSwitch.ColorOf(k.Fit), tf | TextFormatFlags.Right);
            return;
        }
        (string rating, Color f) = Rating(c[0].Use.Gpu);
        string text = $"VRAM ≈ {Gb(c[0].Use.Gpu)}" + (rating.Length > 0 ? $"  {(rating == Lang.T("fit.good") ? "✓" : rating == Lang.T("fit.tight") ? "~" : "✗")} {rating}" : "");
        TextRenderer.DrawText(g, text, Font, new Rectangle(r.Right - cols, r.Y, S(200), r.Height), f, tf | TextFormatFlags.Right);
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
        TextRenderer.DrawText(g, ht, Font, new Rectangle(r.Right - S(250), r.Y, S(240), r.Height), PlacementSwitch.ColorOf(h.Fit), tf | TextFormatFlags.Right);
    }

    /// <summary>Gewählte Variante bzw. Betriebsart: Aufteilung der Schätzung in der Statuszeile (GGUF hier, EXL3 im Exllama-Teil).</summary>
    private void HfVariantChanged()
    {
        if (hfFlm) { FlmVariantChanged(); return; }
        if (hfBasalt) { BasaltVariantChanged(); return; }
        if (hfExl) { HfExlVariantChanged(); return; }
        if (download != null || hfVariants.SelectedItem is not GgufVariant v || HfChecks(v) is not ModeCheck[] c) return;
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
        HfReport($"{v.Label}, {HfGgufPlaces[mode]}: {split}", k.Fit == Fitness.Bad ? ThemeColors.Red : ThemeColors.Dimmed);
    }

    private void CheckHfButton() =>
        hfLoad.Enabled = download == null && (hfFlm ? hfVariants.SelectedItem is FlmModel
                                              : hfBasalt ? hfVariants.SelectedItem is BasaltPack
                                              : hfModel != null && hfVariants.SelectedItem is GgufVariant or Exl3Variant);

    private void HfReport(string text, Color color)
    {
        hfStatus.Text = text;
        hfStatus.ForeColor = color;
    }

    private async Task HfDownloadAsync()
    {
        if (hfFlm) { await FlmDownloadAsync(); return; }
        if (hfBasalt) { await BasaltDownloadAsync(); return; }
        if (hfExl) { await HfExlDownloadAsync(); return; }
        if (hfModel == null || hfVariants.SelectedItem is not GgufVariant v) return;
        string repo = hfModel.Id;
        GgufVariant? proj = hfMmproj.SelectedItem as GgufVariant;
        int mode = Math.Clamp(hfPlacement.SelectedIndex, 0, 2);   // 0 = nur VRAM, 1 = RAM + VRAM, 2 = nur CPU
        int ctx = Math.Min(HfContextValue, hfHeader?.ContextTrained > 0 ? hfHeader.ContextTrained : int.MaxValue);
        if (LlamaModels.Used().Contains(LlamaModels.RelPath(v.FirstFile))
            && MessageBox.Show(this, Lang.T("models.0IsAlreadyAdded2", v.FirstFile),
                               Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        download = new CancellationTokenSource();
        hfLoad.Enabled = false;
        hfCancel.Text = Lang.T("models.cancelDownload");
        hfProgress.Visible = true;
        hfProgress.Value = 0;
        var progress = new Progress<(string Text, double Share)>(x =>
        {
            HfReport(x.Text, ThemeColors.Yellow);
            if (x.Share >= 0) hfProgress.Value = Math.Clamp((int)(x.Share * 1000), 0, 1000);
        });
        hfProgress.Maximum = 1000;
        try
        {
            // je Modell ein Ordner: Data\Models\llama.cpp\<Modell>\ mit allen Teilen und der mmproj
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
            HfReport(Lang.T("models.added"), ThemeColors.Yellow);
            hfProgress.Visible = false;
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            string how = hybrid ? (e.CpuMoe > 0 ? Lang.T("models.ramVram0Layers", e.CpuMoe) : Lang.T("models.ramVram0Layers2", e.GpuLayers))
                : mode == 0 && e.Placement == Placement.Cpu ? Lang.T("models.doesNotFitInto")
                : mode == 0 && (e.Placement != Placement.Gpu || e.CpuMoe > 0) ? Lang.T("models.doesNotFullyFit")
                : ".";
            Status(Lang.T("models.0IsAdded", id) + how +
                   (restarted ? Lang.T("models.adjustTheSettingsHere") : RestartDeferred), restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (OperationCanceledException) { HfReport(Lang.T("models.cancelledPartlyDownloadedFiles"), ThemeColors.Red); }
        catch (Exception ex) { HfReport(ex.Message, ThemeColors.Red); }
        finally
        {
            download?.Dispose();
            download = null;
            hfCancel.Text = Lang.T("models.cancel");
            if (!IsDisposed) { hfProgress.Visible = false; CheckHfButton(); }
        }
    }

    // ================================================================== Schließen

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (testCts != null && e.CloseReason == CloseReason.UserClosing)
        {
            if (MessageBox.Show(this, Lang.T("models.aTestIsRunning"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            { e.Cancel = true; return; }
            testCts.Cancel();   // beendet den Testserver
        }
        if (download != null && e.CloseReason == CloseReason.UserClosing)
        {
            if (MessageBox.Show(this, Lang.T("models.aDownloadIsRunning"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            { e.Cancel = true; return; }
            download.Cancel();
        }
        else if (changed && current is ModelItem && e.CloseReason == CloseReason.UserClosing &&
                 MessageBox.Show(this, Lang.T("models.theChangesAreNot"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        { e.Cancel = true; return; }
        clock.Stop();
        hfCts?.Cancel();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) clock.Dispose();
        base.Dispose(disposing);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.S) && detail.Visible && save.Enabled) { _ = SaveAsync(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ================================================================== Speicher-Grafik

    /// <summary>
    /// Zwei gestapelte Balken: oben der Grafikspeicher (Gewichte, Kontext, Puffer, Bild gegen den VRAM der Karte), darunter der
    /// Arbeitsspeicher (Gewichte und Kontext, die im RAM liegen, gegen den RAM des PCs; gestrichelt: jetzt frei). So sieht man,
    /// wie sich das Modell bei der gewählten Betriebsart auf VRAM und RAM verteilt. Gelbe Dreiecke: gemessene Werte.
    /// </summary>
    private sealed class MemoryBar : Control
    {
        private Estimate? s;
        private long gpuTotal, ramTotal, ramFree;
        private long? measuredGpu, measuredRam;

        public MemoryBar()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            BackColor = ThemeColors.Background;
        }

        public void Set(Estimate? estimate, long gpuTotalBytes, long? measuredGpuBytes, long ramTotalBytes = 0, long ramFreeBytes = 0, long? measuredRamBytes = null)
        {
            s = estimate;
            gpuTotal = gpuTotalBytes;
            measuredGpu = measuredGpuBytes;
            ramTotal = ramTotalBytes;
            ramFree = ramFreeBytes;
            measuredRam = measuredRamBytes;
            Invalidate();
        }

        private int S(int px) => (int)Math.Round(px * DeviceDpi / 96f);
        private static readonly System.Globalization.CultureInfo De = System.Globalization.CultureInfo.GetCultureInfo(Lang.IsGerman ? "de-DE" : "en-US");   // Zahlen wie in der Sprache der Oberfläche
        private static string G(long b) => (b / 1073741824.0).ToString("0.0", De);

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var small = new Font(Font.FontFamily, Font.Size * 0.85f);
            using var bold = new Font(small, FontStyle.Bold);
            int labelW = S(42), sumW = S(96), h = S(14);
            int trackW = Math.Max(S(60), Width - labelW - sumW);

            var vram = s == null ? Array.Empty<(string, long, Color)>() : new (string Name, long Bytes, Color Color)[]
            {
                (Lang.T("models.weights"), s.Weights, ThemeColors.Purple), (Lang.T("models.context"), s.Context, ThemeColors.Blue),
                (Lang.T("models.buffer"), s.Buffer, ThemeColors.Yellow), (Lang.T(s.WithLora ? "lora.imageAndLora" : "models.image"), s.Image, ThemeColors.Green),
            };
            long gpuUse = s?.Gpu ?? 0;
            Row(0, "VRAM", vram, gpuUse, gpuTotal, gpuTotal > 0 ? gpuTotal - Reserve : 0, measuredGpu,
                gpuTotal > 0 ? $"{G(gpuUse)} / {G(gpuTotal)} GB" : $"{G(gpuUse)} GB", gpuUse == 0 ? Lang.T("models.notUsed") : null);

            var ram = s == null ? Array.Empty<(string, long, Color)>() : new (string Name, long Bytes, Color Color)[]
            {
                (Lang.T("models.weights"), s.WeightsRam, ThemeColors.Purple), (Lang.T("models.context"), s.ContextRam, ThemeColors.Blue),
            };
            long ramUse = s?.Ram ?? 0;
            Row(S(32), "RAM", ram, ramUse, ramTotal, ramTotal > 0 ? ramFree : 0, measuredRam,
                ramTotal > 0 ? $"{G(ramUse)} / {G(ramTotal)} GB" : $"{G(ramUse)} GB", ramUse < (64L << 20) ? Lang.T("models.hardlyUsed") : null);

            // Legende: je Speicher eine Zeile mit den Anteilen in GB (bricht bei Platzmangel um), dann die Messwerte
            int lx = 0, ly = S(66), lineH = S(18);
            void NewLine() { lx = labelW; ly += lineH; }
            void Lead(string t)
            {
                lx = 0;
                TextRenderer.DrawText(g, t, bold, new Point(0, ly + S(2)), ThemeColors.Dimmed);
                lx = labelW;
            }
            void Item(Action<int> mark, string t, Color text)
            {
                int w = S(14) + TextRenderer.MeasureText(t, small).Width;
                if (lx > labelW && lx + w > Width) NewLine();
                mark(lx);
                TextRenderer.DrawText(g, t, small, new Point(lx + S(14), ly + S(2)), text);
                lx += w + S(8);
            }
            void Dot(Color c, string name, long bytes) => Item(x =>
            {
                using var b = new SolidBrush(c);
                using var dot = Skin.RoundedRect(new RectangleF(x, ly + S(5), S(10), S(10)), Skin.ControlRadius(this) > 0 ? S(3) : 0);
                g.FillPath(b, dot);
            }, $"{name} {G(bytes)}", ThemeColors.Dimmed);
            if (s != null)
            {
                Lead("VRAM");
                Dot(ThemeColors.Purple, Lang.T("models.weights"), s.Weights);
                Dot(ThemeColors.Blue, Lang.T("models.context"), s.Context);
                Dot(ThemeColors.Yellow, Lang.T("models.buffer"), s.Buffer);
                if (s.Image > 0) Dot(ThemeColors.Green, Lang.T(s.WithLora ? "lora.imageAndLora" : "models.image"), s.Image);
                ly += lineH;
                Lead("RAM");
                Dot(ThemeColors.Purple, Lang.T("models.weights"), s.WeightsRam);
                Dot(ThemeColors.Blue, Lang.T("models.context"), s.ContextRam);
                if (ramTotal > 0)
                    Item(x =>
                    {
                        using var dash = new Pen(ThemeColors.Dimmed, 1) { DashStyle = DashStyle.Dash };
                        g.DrawLine(dash, x + S(5), ly + S(3), x + S(5), ly + S(16));
                    }, Lang.T("models.freeNow"), ThemeColors.Dimmed);
                ly += lineH;
            }
            if (measuredGpu != null || measuredRam != null)
            {
                lx = 0;
                using (var b = new SolidBrush(ThemeColors.Yellow))
                    g.FillPolygon(b, new[] { new PointF(lx, ly + S(15)), new PointF(lx + S(10), ly + S(15)), new PointF(lx + S(5), ly + S(5)) });
                string t = Lang.T("models.measured") + (measuredGpu is long mg ? $" VRAM {G(mg)} GB" : "") + (measuredGpu != null && measuredRam != null ? " ·" : "") +
                           (measuredRam is long mr ? $" RAM {G(mr)} GB" : "");
                TextRenderer.DrawText(g, t, small, new Point(lx + S(14), ly + S(2)), ThemeColors.Yellow);
            }

            void Row(int y, string label, (string Name, long Bytes, Color Color)[] parts, long use, long total, long mark, long? measured, string sum, string? empty)
            {
                TextRenderer.DrawText(g, label, bold, new Rectangle(0, y, labelW, h + S(4)), ThemeColors.Text, TextFormatFlags.VerticalCenter);
                var track = new Rectangle(labelW, y + S(2), trackW, h);
                using var trackPath = Skin.RoundedRect(track, Skin.ControlRadius(this) > 0 ? h / 2f : 0);
                using (var b = new SolidBrush(ThemeColors.IsDark ? ThemeColors.Surface : ThemeColors.Border)) g.FillPath(b, trackPath);
                TextRenderer.DrawText(g, sum, small, new Rectangle(track.Right + S(6), y, sumW - S(6), h + S(4)),
                                      total > 0 && use > total ? ThemeColors.Red : ThemeColors.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
                double scale = Math.Max(Math.Max(total, use), measured ?? 0) * 1.02;
                if (empty != null)
                    TextRenderer.DrawText(g, empty, small, new Rectangle(track.X + S(8), track.Y, track.Width, h), ThemeColors.Dimmed, TextFormatFlags.VerticalCenter);
                else if (scale > 0)
                {
                    float x = track.X;
                    g.SetClip(trackPath);
                    foreach (var (_, bytes, color) in parts)
                    {
                        float w = (float)(bytes / scale * track.Width);
                        if (w <= 0) continue;
                        using var b = new SolidBrush(color);
                        g.FillRectangle(b, x, track.Y, w, h);
                        x += w;
                    }
                    if (total > 0)
                    {
                        float gx = track.X + (float)(total / scale * track.Width);
                        if (use > total)
                        {
                            using var red = new SolidBrush(Color.FromArgb(120, ThemeColors.Red));
                            g.FillRectangle(red, gx, track.Y, x - gx, h);
                        }
                        g.ResetClip();
                        using var border = new Pen(ThemeColors.Text, S(2));
                        g.DrawLine(border, gx, track.Y - S(2), gx, track.Bottom + S(2));
                        if (mark > 0)
                        {
                            float rx = track.X + (float)(mark / scale * track.Width);
                            using var stroke = new Pen(ThemeColors.Dimmed, 1) { DashStyle = DashStyle.Dash };
                            g.DrawLine(stroke, rx, track.Y, rx, track.Bottom);
                        }
                    }
                    g.ResetClip();
                }
                // Gemessen: gelbes Dreieck unter dem Balken, Wert daneben (links davon, wenn rechts kein Platz ist)
                if (measured is long m && m > 0 && scale > 0)
                {
                    float mx = track.X + (float)(m / scale * track.Width);
                    using (var b = new SolidBrush(ThemeColors.Yellow))
                        g.FillPolygon(b, new[] { new PointF(mx - S(5), track.Bottom + S(9)), new PointF(mx + S(5), track.Bottom + S(9)), new PointF(mx, track.Bottom + S(2)) });
                    string t = G(m) + " GB";
                    int tw = TextRenderer.MeasureText(t, small).Width;
                    int tx = mx + S(8) + tw <= Width ? (int)mx + S(7) : (int)mx - S(7) - tw;
                    TextRenderer.DrawText(g, t, small, new Point(tx, track.Bottom + S(1)), ThemeColors.Yellow);
                }
            }
        }
    }
}
