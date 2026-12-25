using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Local_AI_Manager;

/// <summary>
/// Statusfenster unter Linux, wie unter Windows: Kopfzeile mit Knöpfen und LED, darunter die selbst gezeichneten
/// Abschnitte (StatusView), unten Modell auswählen und vorladen. Ohne Tray-Symbol hat die Kopfzeile einen Menüknopf.
/// </summary>
internal sealed class StatusWindow : Window
{
    private readonly StatusView view = new();
    private readonly ComboBox selection = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button load = new() { Content = Lang.T("images.load"), Width = 84 };
    private readonly Button unload = new() { Content = Lang.T("status.unload"), Width = 84 };
    private readonly Button images;
    private AppState z = new();

    public event Action<string>? LoadClicked;
    public event Action<string>? UnloadClicked;
    public event Action<Tool>? UpdateClicked;
    public event Action<Tool>? UninstallClicked;
    public event Action<Tool>? DeleteOldClicked;
    public event Action<Tool>? RollbackClicked;
    public event Action? RestartSwapClicked;
    public event Action? ChatClicked;
    public event Action? ModelsClicked;
    /// <summary>Klick auf „ComfyUI“ (Rezepte, Modelle, Figuren und Extras verwalten).</summary>
    public event Action? ImagesClicked;
    public event Action? TranslateClicked;

    /// <param name="menu">Befehle des Tray-Menüs: als Kontextmenü (Rechtsklick) und – ohne Tray – hinter dem Menüknopf.</param>
    public StatusWindow(Func<ContextMenu> menu, bool menuButton)
    {
        Title = AppInfo.Title;
        Icon = Ui.AppIcon();
        Width = 540;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ContextMenu = menu();

        // Kopfzeile: Titel, Chat, Modelle, ComfyUI, Translate, (Menü)
        var title = new TextBlock { Text = "Local AI Manager", FontSize = 18, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(10, 0, 0, 0) };
        buttons.Children.Add(SmallButton("Chat", () => ChatClicked?.Invoke()));
        buttons.Children.Add(SmallButton(Lang.T("images.models"), () => ModelsClicked?.Invoke()));
        images = SmallButton("ComfyUI", () => ImagesClicked?.Invoke());
        buttons.Children.Add(images);
        buttons.Children.Add(SmallButton("Translate", () => TranslateClicked?.Invoke()));
        if (menuButton)
        {
            var more = new Button { Content = Lang.T("status.menu"), Padding = new Thickness(10, 2), MinHeight = 28 };
            more.Click += (_, _) => { ContextMenu c = menu(); c.Open(more); };
            buttons.Children.Add(more);
        }
        // Zustand von llama-swap (Punkt und Text) steht unter „Versionen“ neben llama-swap
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), Margin = new Thickness(16, 12, 16, 0) };
        header.Children.Add(title);
        Grid.SetColumn(buttons, 1);
        header.Children.Add(buttons);

        // Leiste unten: Modell auswählen und vorladen
        load.Classes.Add("accent");
        load.Click += (_, _) => { if (Selected is ModelEntry m) LoadClicked?.Invoke(m.Id); };
        unload.Click += (_, _) => { if (Selected is ModelEntry m) UnloadClicked?.Invoke(m.Id); };
        selection.SelectionChanged += (_, _) => CheckButtons();
        var strip = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(16, 0, 16, 14), ColumnSpacing = 8 };
        strip.Children.Add(selection);
        Grid.SetColumn(load, 1);
        strip.Children.Add(load);
        Grid.SetColumn(unload, 2);
        strip.Children.Add(unload);

        // dezente Info-Zeile ganz unten: Projektseite und Webseite des Autors
        // Projekt links, Webseite rechts
        var info = new DockPanel { LastChildFill = false, Margin = new Thickness(16, 0, 16, 8) };
        var repo = new HyperlinkButton { Content = Lang.T("status.project"), NavigateUri = new Uri(AppInfo.RepoUrl), Padding = new Thickness(0), FontSize = 11 };
        var website = new HyperlinkButton { Content = "Fototour und Technik", NavigateUri = new Uri(AppInfo.WebsiteUrl), Padding = new Thickness(0), FontSize = 11 };
        DockPanel.SetDock(repo, Dock.Left);
        DockPanel.SetDock(website, Dock.Right);
        info.Children.Add(repo);
        info.Children.Add(website);

        view.UpdateClicked += w => UpdateClicked?.Invoke(w);
        view.UninstallClicked += w => UninstallClicked?.Invoke(w);
        view.DeleteOldClicked += w => DeleteOldClicked?.Invoke(w);
        view.RollbackClicked += w => RollbackClicked?.Invoke(w);
        view.RestartSwapClicked += () => RestartSwapClicked?.Invoke();
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        DockPanel.SetDock(info, Dock.Bottom);
        root.Children.Add(info);
        DockPanel.SetDock(strip, Dock.Bottom);
        root.Children.Add(strip);
        root.Children.Add(view);
        Content = root;
        Display(z);
    }

    private static Button SmallButton(string text, Action click)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 2), MinHeight = 28 };
        b.Click += (_, _) => click();
        return b;
    }

    private ModelEntry? Selected => (selection.SelectedItem as ComboBoxItem)?.Tag as ModelEntry;

    /// <summary>Modellliste für die Auswahl aktualisieren (Auswahl bleibt erhalten).</summary>
    public void SetModels(IReadOnlyList<ModelEntry> models)
    {
        var current = selection.Items.OfType<ComboBoxItem>().Select(i => (ModelEntry)i.Tag!).ToList();
        // Id und Name vergleichen (record): sonst bliebe nach dem Umbenennen der alte Name stehen
        if (current.SequenceEqual(models)) return;
        string? selected = Selected?.Id;
        selection.Items.Clear();
        foreach (ModelEntry m in models) selection.Items.Add(new ComboBoxItem { Tag = m, Content = m.ToString() });
        int i = models.ToList().FindIndex(m => m.Id == selected);
        selection.SelectedIndex = i >= 0 ? i : (models.Count > 0 ? 0 : -1);
        MarkLoaded();
        CheckButtons();
    }

    /// <summary>Geladene Modelle in der Auswahl grün mit Punkt.</summary>
    private void MarkLoaded()
    {
        foreach (ComboBoxItem item in selection.Items.OfType<ComboBoxItem>())
        {
            var m = (ModelEntry)item.Tag!;
            bool loaded = z.Models.Any(x => x.Id == m.Id);
            string text = (loaded ? "●  " : "") + m;
            if (!Equals(item.Content, text)) item.Content = text;
            if (loaded) item.Foreground = StatusView.Green;
            else item.ClearValue(ForegroundProperty);
        }
    }

    private void CheckButtons()
    {
        string? id = Selected?.Id;
        RunningModel? run = id == null ? null : z.Models.FirstOrDefault(m => m.Id == id);
        load.IsEnabled = id != null && z.SwapRunning && run is not { Ready: true };
        unload.IsEnabled = run != null;
        load.Content = run is { Switching: true } ? Lang.T("status.loading") : run is { Ready: true } ? Lang.T("status.loaded") : Lang.T("images.load");
    }

    public void Display(AppState updated)
    {
        z = updated;
        MarkLoaded();
        CheckButtons();
        // ohne ComfyUI gibt es keine Bilder und Rezepte
        images.IsEnabled = !z.ComfyMissing;
        ToolTip.SetTip(images, z.ComfyMissing ? Lang.T("status.comfyuiIsNotInstalled") : Lang.T("status.recipesModelsCharactersAnd"));
        view.Display(z);
    }
}

/// <summary>Die Abschnitte des Statusfensters, selbst gezeichnet wie unter Windows (StatusWindow.OnPaint).</summary>
internal sealed class StatusView : Control
{
    // Farben aus App.axaml, passend zum gerade gültigen Design (hell oder dunkel)
    public static IBrush TextBrush => Ui.Brush("LkText");
    public static IBrush Dimmed => Ui.Brush("LkDimmed");
    public static IBrush Surface => Ui.Brush("LkSurface");
    public static IBrush Border => Ui.Brush("LkBorder");
    public static IBrush Accent => Ui.Brush("LkAccent");
    public static IBrush Red => Ui.Brush("LkRed");
    public static IBrush Yellow => Ui.Brush("LkYellow");
    public static IBrush Green => Ui.Brush("LkGreen");
    public static IBrush Blue => Ui.Brush("LkBlue");

    /// <summary>LED im Tray-Symbol: immer die kräftigen Farben (das Tray folgt nicht dem Design des Managers).</summary>
    public static IBrush TrayLed(Led led) => new SolidColorBrush(led switch
    {
        Led.Red => Color.FromRgb(0xE5, 0x53, 0x4B),
        Led.Yellow => Color.FromRgb(0xE8, 0xC1, 0x3E),
        Led.Blue => Color.FromRgb(0x4B, 0x9B, 0xFF),
        _ => Color.FromRgb(0x3F, 0xC3, 0x80),
    });

    public static IBrush From(Led led) => led switch
    {
        Led.Red => Red,
        Led.Yellow => Yellow,
        Led.Blue => Blue,
        _ => Green,
    };

    private const double FText = 13, FSmall = 11.5, FTitle = 12.5;
    private static readonly Typeface Regular = new(FontFamily.Default);
    private static readonly Typeface SemiBold = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private AppState z = new();
    private DrawingContext? g;
    private double y, width;
    private double contentHeight = 300;
    private readonly List<(Rect Field, Tool W, ToolAction A)> updateFields = new();
    private readonly List<Rect> releaseFields = new();   // Texte der eigenen Programme: Klick öffnet die Release-Seite
    private bool overRelease;
    private (Tool W, ToolAction A)? hover;
    private Rect restartLink;   // Feld von „jetzt neu starten“ (leer = nicht gezeigt)
    private bool overRestart;

    public event Action<Tool>? UpdateClicked;
    public event Action<Tool>? UninstallClicked;
    public event Action<Tool>? DeleteOldClicked;
    public event Action<Tool>? RollbackClicked;
    /// <summary>Klick auf „jetzt neu starten“: vorgemerkten Neustart von llama-swap sofort ausführen.</summary>
    public event Action? RestartSwapClicked;

    public StatusView()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();   // Design gewechselt: mit den neuen Farben zeichnen
    }

    public void Display(AppState updated)
    {
        z = updated;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsFinite(availableSize.Width) ? availableSize.Width : 540, contentHeight);

    public override void Render(DrawingContext context)
    {
        g = context;
        width = Bounds.Width;
        y = 0;
        restartLink = default;

        if (z.KeyMissing)
            TextLine(Lang.T("status.apiKeyMissingIn"), null, Red, FSmall);
        Models();
        Utilization();
        Images();
        TextModels();
        Services();
        Versions();
        y += 8;
        Section(Lang.T("status.preloadModel"));
        y += 4;
        g = null;

        // Höhe an den Inhalt anpassen (das Fenster wächst mit, SizeToContent)
        if (Math.Abs(y - contentHeight) > 1)
        {
            contentHeight = y;
            Dispatcher.UIThread.Post(InvalidateMeasure);
        }
    }

    // ------------------------------------------------------------------ Abschnitte (wie unter Windows)

    private void Models()
    {
        Section(Lang.T("status.modelsLlamaSwap"));
        if (!z.SwapRunning)
        {
            TextLine(z.SwapStarting ? Lang.T("status.llamaSwapIsStarting") : Lang.T("status.llamaSwapIsOff"), null, z.SwapStarting ? Yellow : Dimmed);
            return;
        }
        if (z.Models.Count == 0)
            TextLine(Lang.T("status.noModelLoadedGraphics"), null, Dimmed);
        foreach (RunningModel m in z.Models)
        {
            IBrush c = m.Ready ? Green : m.Switching ? Yellow : Dimmed;
            TextLine("●  " + m.DisplayName, m.StatusText, TextBrush, FText, c);
        }
        // Modelle fehlender Teile bietet llama-swap nicht an (config.aktiv.yaml) – nach Grund zusammengefasst
        // „ComfyUI fehlt“ nicht: das steht schon in der Werkzeugliste (ComfyUI nicht installiert)
        foreach (var group in z.Hidden.Select(a => (Id: a[..Math.Max(0, a.IndexOf(" ("))], Reason: a[(a.IndexOf(" (") + 2)..].TrimEnd(')')))
                                      .Where(a => a.Reason != Lang.T("setup.comfyuiMissing")).GroupBy(a => a.Reason))
            TextLine(Lang.T("status.hiddenGroup", group.Key) + string.Join(", ", group.Select(a => a.Id)), null, Dimmed, FSmall);
        if (z.SwapRestartPending) RestartPending();
    }

    /// <summary>Neue/geänderte Modelle warten auf den Neustart von llama-swap: Grund und Link „jetzt neu starten“.</summary>
    private void RestartPending()
    {
        double h = LineHeight(FSmall) + 2;
        FormattedText fl = Format(Lang.T("status.restartNow"), FSmall, Yellow);
        restartLink = new Rect(width - 16 - fl.Width, y, fl.Width, h);
        g!.DrawText(fl, new Point(restartLink.X, y + 1));
        g.DrawLine(new Pen(Yellow, 1), new Point(restartLink.Left, restartLink.Bottom - 2), new Point(restartLink.Right, restartLink.Bottom - 2));
        string text = Lang.T("status.newChangedModelsRestart") + (z.SwapRestartWaitingFor is string why ? $" ({why})" : "");
        g.DrawText(Format(text, FSmall, Yellow, restartLink.Left - 26), new Point(16, y + 1));
        y += h;
    }

    private void Utilization()
    {
        // Aufbau: Prozessor-Kopfzeile (Name · °C · W), CPU, NPU, RAM; dann je Grafik Kopfzeile, GPU, VRAM.
        // NVIDIA aus nvidia-smi, andere Hersteller (z. B. Radeon 860M: VRAM = zugewiesener Speicher) aus Sensors.
        Section(Lang.T("status.utilization"));
        SensorReading s = z.Sensors;
        if (s.CpuName != null) TextLine(DeviceHeader(s.CpuName, s.CpuTemperature, s.CpuWatt), null, Dimmed, FSmall);
        Bar("CPU", (z.CpuPercent ?? 0) / 100.0, z.CpuPercent is double cpu ? $"{cpu:0} %" : "…");
        if (s.NpuLoad is int npu) Bar("NPU", npu / 100.0, $"{npu} %");
        double ram = z.RamTotalGb > 0 ? z.RamUsedGb / z.RamTotalGb : 0;
        Bar("RAM", ram, $"{z.RamUsedGb:0.0} / {z.RamTotalGb:0} GB");
        var gpus = new List<GpuInfo>();
        if (z.Gpu is GpuInfo nvidia) gpus.Add(nvidia);
        gpus.AddRange(s.Gpus);
        foreach (GpuInfo gpu in gpus)
        {
            y += 4;
            TextLine(DeviceHeader(gpu.Name.Replace("NVIDIA ", ""), gpu.Temperature, gpu.Watt), null, Dimmed, FSmall);
            Bar("GPU", gpu.Last / 100.0, $"{gpu.Last} %");
            if (gpu.VramTotalMb > 0)
                Bar("VRAM", (double)gpu.VramUsedMb / gpu.VramTotalMb, $"{gpu.VramUsedMb / 1024.0:0.0} / {gpu.VramTotalMb / 1024.0:0.#} GB");
        }
        if (z.Gpu == null && z.GpuMissing)
            TextLine(Hardware.HasNvidia ? Lang.T("status.graphicsCardNvidiaSmi")
                     : (gpus.Count == 0 ? $"{Hardware.Summary()}   ·   " : "") + $"llama.cpp: {Hardware.BackendName(Hardware.WantedBackend)}", null, Dimmed, FSmall);
    }

    /// <summary>Kopfzeile eines Geräts: Name, dahinter Temperatur und Leistung, soweit bekannt.</summary>
    private static string DeviceHeader(string name, int? temperature, double? watt) =>
        name + (temperature is int t ? $"   ·   {t} °C" : "") + (watt is double w ? $"   ·   {w:0} W" : "");

    private void Images()
    {
        Section("ComfyUI");
        RunningModel? cm = z.ComfyModel;
        ComfyState? c = cm is { Ready: true } ? z.Comfy : null;
        if (z.ComfyMissing)
            StatusLine("ComfyUI", Dimmed, Lang.T("status.notInstalledOptional"));
        else if (cm == null && z.Mcp is { Running: true })
            StatusLine("ComfyUI", Yellow, Lang.T("status.startingFreeingGpu"));
        else if (cm == null)
            StatusLine("ComfyUI", Dimmed, Lang.T("status.off"), Lang.T("status.startsWithNextImage"));
        else if (!cm.Ready)
            StatusLine("ComfyUI", Yellow, cm.StatusText);
        else if (c is { Computing: true })
            StatusLine("ComfyUI", Blue, Lang.T("status.computing"));
        else
            StatusLine("ComfyUI", Green, Lang.T("status.ready"), c != null ? Lang.T("status.waitingForJobs") : null);

        if (c != null)
        {
            // Auftrag des ComfyUI-MCP: oben der ganze Auftrag (Teil x/N), darunter der laufende Teil
            if (c.Computing && c.Parts > 0)
                Bar(Lang.T("status.total"), c.Done, Lang.T("status.part012", c.Part, c.Parts, c.Done * 100), Blue);
            if (c.Computing && c.Step is int s && c.Max is int mx && mx > 0)
                Bar(Lang.T("status.step"), (double)s / mx, $"{s} / {mx}" + (c.Parts > 0 ? (c.Tiles > 1 ? Lang.T("status.tile", c.Tile, c.Tiles) : "")
                                                                 : c.Pass > 1 ? Lang.T("status.pass", c.Pass) : ""), Blue);
            if (c.Queued > 0)
                TextLine(Lang.T("status.queue0MoreJob", c.Queued), null, TextBrush, FSmall);
        }

        // Rezept aus comfy-mcp
        McpState? r = z.Mcp;
        if (r == null) return;
        y += 4;
        if (r.Running)
            TextLine(Lang.T("status.recipe") + r.Recipe, Lang.T("status.running2") + TimeText.Duration(DateTime.Now - r.Start), Accent, FText, Accent);
        else if (r.State == "done")
        {
            string duration = r.End is DateTime end ? $"{(int)(end - r.Start).TotalSeconds} s" : "";
            TextLine(Lang.T("status.last") + r.Recipe, $"{duration}  ·  {TimeText.Ago(r.End ?? r.Start)}", TextBrush, FText, Dimmed);
        }
        else if (r.State == "error")
        {
            TextLine(Lang.T("status.error") + r.Recipe, TimeText.Ago(r.End ?? r.Start), Red, FText, Dimmed);
            if (!string.IsNullOrEmpty(r.Error)) TextLine(r.Error, null, Red, FSmall);
        }
        else if (r.Hung)
            TextLine(Lang.T("status.recipe") + r.Recipe, Lang.T("status.noResponse"), Yellow, FText, Yellow);

        if (r.Models.Length > 0) TextLine(Lang.T("status.model") + string.Join(", ", r.Models), null, Dimmed, FSmall);
        var extra = new List<string>();
        if (r.Loras.Length > 0) extra.Add("LoRA: " + string.Join(", ", r.Loras));
        if (!string.IsNullOrEmpty(r.Style) && r.Style != "ohne") extra.Add(Lang.T("status.style") + r.Style);
        if (!string.IsNullOrEmpty(r.Character) && r.Character != "keine") extra.Add(Lang.T("status.character") + r.Character);
        if (extra.Count > 0) TextLine(string.Join("   ·   ", extra), null, Dimmed, FSmall);
        var info = new List<string>();
        if (!string.IsNullOrEmpty(r.Size)) info.Add(r.Size.Replace("Groesse ", ""));
        if (!string.IsNullOrEmpty(r.Seed)) info.Add("Seed " + r.Seed);
        if (info.Count > 0) TextLine(string.Join("   ·   ", info), null, Dimmed, FSmall);
    }

    /// <summary>Dauerdienste neben ComfyUI: ComfyUI-MCP (Bildwerkzeuge) und SearXNG (Websuche des Chats).</summary>
    private void Services()
    {
        Section(Lang.T("status.services"));
        const string mcp = "ComfyUI-MCP";
        if (z.McpMissing)
            StatusLine(mcp, Dimmed, Lang.T("status.off"), Lang.T("status.notSetUpOnLinux"));
        else if (z.ComfyMissing)
            StatusLine(mcp, Dimmed, Lang.T("status.off"), Lang.T("status.comfyuiMissing"));
        else if (z.McpServiceError != null)
            ServiceError(mcp, ImageMcp.Port, z.McpServiceError);
        else if (z.McpServiceReady)
            StatusLine(mcp, Green, Lang.T("status.ready"), Lang.T("status.portNumber", ImageMcp.Port));
        else if (z.McpServiceRunning)
            StatusLine(mcp, Yellow, Lang.T("status.starting"), Lang.T("status.portNumber", ImageMcp.Port));
        else
            StatusLine(mcp, Red, Lang.T("status.off"), Lang.T("status.startsWithSwap"));

        // Suchdienst für den Chat (läuft mit dem Manager, sobald installiert)
        if (!Updater.Exists(Tool.SearXng)) return;
        string search = Lang.T("status.searxngName");
        if (z.SearchError != null)
            ServiceError(search, SearXng.Port, z.SearchError);
        else if (z.SearchReady)
            StatusLine(search, Green, Lang.T("status.ready"), Lang.T("status.portNumber", SearXng.Port));
        else
            StatusLine(search, Yellow, Lang.T("status.starting"), Lang.T("status.portNumber", SearXng.Port));
    }

    private void ServiceError(string name, int port, string error)
    {
        StatusLine(name, Red, Lang.T("status.failed"), Lang.T("status.portNumber", port));
        TextLine(error, null, Red, FSmall);
    }

    private void TextModels()
    {
        if (z.TextLive is TextLive l)
        {
            Section(Lang.T("status.textRunning"));
            string status = l.Phase == Lang.T("status.answer") ? Lang.T("status.writing") : Lang.T("status.readingThePrompt");
            if (l.QueueCount > 0) status += Lang.T("status.waiting", l.QueueCount);
            TextLine(l.Model, status, TextBrush, FText, Accent);

            if (l.PromptTotal is int total && total > 0)
            {
                if (l.Phase == Lang.T("status.answer") || l.PromptRead is int)
                {
                    int read = l.Phase == Lang.T("status.answer") ? total : Math.Min(l.PromptRead ?? 0, total);
                    Bar("Prompt", (double)read / total, $"{read:N0} / {total:N0}", Blue);
                }
                else TextLine("Prompt", $"{total:N0} Token", Dimmed, FText, TextBrush);   // Fortschritt liefert die Engine nicht
            }
            var prompt = new List<string>();
            if (l.PromptTokS is double ps) prompt.Add((l.Phase == Lang.T("status.answer") ? Lang.T("status.approx") : "") + $"{ps:N0} Token/s");
            if (l.Reused > 0) prompt.Add(Lang.T("status.0N0FromCache", l.Reused));
            if (prompt.Count > 0) TextLine(Lang.T("status.readPrompt"), string.Join("  ·  ", prompt), Dimmed, FSmall, TextBrush);

            if (l.Phase == Lang.T("status.answer"))
                TextLine(Lang.T("status.answer0N0Tokens", l.Generated), l.TokS is double ts ? $"{ts:0.0} Token/s" : "…", TextBrush, FText, Accent);
            var info = new List<string>();
            if (l.TokSAverage is double medium) info.Add(Lang.T("status.average000", medium));
            if (l.Seconds is double sec) info.Add(Lang.T("status.running2") + TimeText.Duration(TimeSpan.FromSeconds(sec)));
            if (info.Count > 0) TextLine(string.Join("   ·   ", info), null, Dimmed, FSmall);
            return;
        }

        Section(Lang.T("status.textLastRequest"));
        if (z.TextLast is TextLast e)
        {
            TextLine(e.Model, TimeText.Ago(e.End), TextBrush, FText, Dimmed);
            string prompt = Lang.T("status.readPrompt0N0", e.PromptTokens);
            if (e.Reused > 0) prompt += Lang.T("status.0N0FromCache2", e.Reused);
            if (e.PromptSec is double ps) prompt += $"  ·  {ps:0.0} s";
            TextLine(prompt, e.PromptTokS is double pts ? $"{pts:N0} Token/s" : "–", Dimmed, FSmall, TextBrush);
            string response = Lang.T("status.answer0N0Tokens", e.Output);
            if (e.ResponseSec is double responseSec) response += $"  ·  {responseSec:0.0} s";
            TextLine(response, e.TokS is double ts ? $"{ts:0.0} Token/s" : "–", Dimmed, FText, Accent);
        }
        else if (z.TokenUnavailable)
            TextLine(Lang.T("status.llamaSwapReturnsNo"), null, Dimmed, FSmall);
        else
            TextLine(z.SwapRunning ? Lang.T("status.noRequestYet") : "–", null, Dimmed);
    }

    /// <summary>Breite, die <see cref="SwapStatus"/> rechts neben dem Namen belegt (für die Spalten der Versionen).</summary>
    private static double SwapStatusWidth() => 10 + 9 + 5 + Format(Lang.T("status.starting"), FSmall, TextBrush).Width;

    /// <summary>Zustand von llama-swap als Punkt und Text rechts neben dem Namen (Zeile „llama-swap“ unter Versionen).</summary>
    private void SwapStatus(double nameRight, double rowY, double h)
    {
        IBrush color = From(z.Led);
        string status = z.Led switch
        {
            Led.Red => Lang.T("status.off"),
            Led.Yellow => z.SwapRunning ? Lang.T("status.loading") : Lang.T("status.starting"),
            Led.Blue => Lang.T("status.computing"),
            _ => Lang.T("status.ready"),
        };
        const double d = 9;
        double x = nameRight + 10;
        g!.DrawEllipse(color, null, new Rect(x, rowY + (h - d) / 2, d, d));
        FormattedText fs = Format(status, FSmall, color);
        g.DrawText(fs, new Point(x + d + 5, rowY + (h - fs.Height) / 2));
    }

    private void Versions()
    {
        Section(Lang.T("status.versions"));
        updateFields.Clear();
        releaseFields.Clear();
        if (z.Versions.Count == 0 || z.VersionsChecked == DateTime.MinValue)
        {
            // llama-swap mit Zustand auch während der Prüfung zeigen
            double hs = LineHeight(FText) + 2;
            FormattedText fl = Format("llama-swap", FText, TextBrush);
            g!.DrawText(fl, new Point(16, y + (hs - fl.Height) / 2));
            SwapStatus(16 + fl.Width, y, hs);
            y += hs;
            TextLine(Lang.T("status.checking"), null, Dimmed, FSmall);
            return;
        }
        ProgramVersions();
        double h = LineHeight(FText) + 2;
        bool idle = z.UpdateRunning == null;
        // erst messen: je Zeile Version, Aktionen (links nach rechts), „alt löschen“, ✕ – dann Zeilen planen (VersionColumns)
        var rows = z.Versions.Select(v =>
        {
            bool missing = !Updater.Exists(v.Tool), running = z.UpdateRunning == v.Tool, installable = Updater.Installable(v.Tool);
            var actions = new List<(string Text, double Size, IBrush Brush, ToolAction? Action, bool Underline)>();
            if (running)
                actions.Add((z.UpdateText ?? Lang.T("status.updating"), FSmall, Yellow, null, false));
            else if ((v.IsNew != null || missing) && installable)
                // fehlendes optionales Werkzeug: Akzentfarbe (kein Fehler); Pflicht-Werkzeug und Update rot
                actions.Add((missing ? Lang.T("status.install") : "→ " + v.IsNew + " (Update)", FText,
                             missing && !Updater.Required(v.Tool) ? Accent : Red, ToolAction.Update, true));
            else if (v.RestOnly)   // Programm aktuell, Engines (Strata) bzw. Pakete (ComfyUI) nicht: Klick startet das Update noch einmal
                actions.Add(("→ " + v.RestName + " (Update)", FText, Red, ToolAction.Update, true));
            else if (missing && !installable)
                actions.Add(("sudo apt install " + v.Name, FSmall, Dimmed, null, false));
            // „→ Version (Downgrade)“ (grau), wenn sich die alte Version zurückspielen lässt
            if (!running && Updater.RollbackSource(v.Tool) != null)
                actions.Add(("→ " + (v.Previous != null ? Updater.ShortVersion(v.Previous) : Lang.T("status.oldVersion")) + " (Downgrade)", FText, Dimmed, ToolAction.Rollback, true));
            string inst = missing ? (Updater.Required(v.Tool) ? Lang.T("images.missing") : "(optional)") : v.Installed ?? "?";
            double name = Format(v.Name, FText, TextBrush, 110).Width + (v.Tool == Tool.LlamaSwap ? SwapStatusWidth() : 0);
            double action = actions.Sum(a => Format(a.Text, a.Size, a.Brush).Width) + Math.Max(0, actions.Count - 1) * 10;
            return (v, missing, inst, actions, old: !running && Updater.OldVersions(v.Tool).Count > 0,
                    remove: !missing && Updater.Uninstallable(v.Tool) && !running,
                    measure: new VersionColumns.Row(name, Format(inst, FText, TextBrush).Width, action, false, false));
        }).ToList();
        string oldText = Lang.T("status.deleteOld");
        VersionColumns.Plan plan = VersionColumns.Make(
            rows.Select(r => r.measure with { Old = r.old, Remove = r.remove }).ToList(), 16, width - 16,
            Format("✕", FText, Dimmed).Width, Format(oldText, FSmall, Dimmed).Width, 10);
        for (int i = 0; i < rows.Count; i++)
        {
            var (v, missing, inst, actions, old, remove, _) = rows[i];
            bool two = plan.TwoLines[i];
            // ✕ = deinstallieren, ganz rechts in der ersten Zeile
            if (remove)
            {
                FormattedText fx = Format("✕", FText, idle ? Dimmed : Ui.Brush("LkBorder"));
                var field = new Rect(plan.RemoveLeft, y, fx.Width, h);
                g!.DrawText(fx, new Point(field.X, y + (h - fx.Height) / 2));
                if (idle) updateFields.Add((field, v.Tool, ToolAction.Uninstall));
            }
            // von rechts füllen: „alt löschen“, Aktionen, Version – bei zwei Zeilen Version allein in der ersten Zeile
            double lineRight = plan.Right;
            double actionWidth = actions.Sum(a => Format(a.Text, a.Size, a.Brush).Width) + Math.Max(0, actions.Count - 1) * 10;
            void Links(double rowY)
            {
                double right = lineRight;
                if (old)
                {
                    FormattedText fo = Format(oldText, FSmall, Dimmed);
                    var field = new Rect(right - fo.Width, rowY, fo.Width, h);
                    g!.DrawText(fo, new Point(field.X, rowY + (h - fo.Height) / 2));
                    g.DrawLine(new Pen(Dimmed, 1), new Point(field.Left, field.Bottom - 3), new Point(field.Right, field.Bottom - 3));
                    if (idle) updateFields.Add((field, v.Tool, ToolAction.DeleteOld));
                    right -= fo.Width + 10;
                }
                // Aktionen links nach rechts, rechtsbündig vor „alt löschen“; zu lang (Fortschritt): gekürzt
                double x = Math.Max(32, right - actionWidth);
                foreach (var a in actions)
                {
                    FormattedText ft = Format(a.Text, a.Size, a.Brush, Math.Max(40, right - x));
                    var field = new Rect(x, rowY, ft.Width, h);
                    g!.DrawText(ft, new Point(x, rowY + (h - ft.Height) / 2));
                    if (a.Underline) g.DrawLine(new Pen(a.Brush, 1), new Point(field.Left, field.Bottom - 2), new Point(field.Right, field.Bottom - 2));
                    if (idle && a.Action is ToolAction act) updateFields.Add((field, v.Tool, act));
                    x += ft.Width + 10;
                }
                lineRight = right - (actions.Count > 0 ? actionWidth + 10 : 0);
            }
            if (!two) Links(y);
            IBrush instColor = missing ? (Updater.Required(v.Tool) ? Red : Dimmed) : v.IsNew == null && !v.RestOnly ? Green : TextBrush;
            FormattedText fi = Format(inst, FText, instColor);
            g!.DrawText(fi, new Point((two ? plan.Right : lineRight) - fi.Width, y + (h - fi.Height) / 2));
            FormattedText fn = Format(v.Name, FText, TextBrush, 110);
            g.DrawText(fn, new Point(16, y + (h - fn.Height) / 2));
            var nameField = new Rect(16, y, fn.Width, h);
            updateFields.Add((nameField, v.Tool, ToolAction.OpenRepo));   // Klick auf den Namen: GitHub-Seite
            if (hover == (v.Tool, ToolAction.OpenRepo))                   // Unterstrich nur, solange die Maus darüber ist
                g.DrawLine(new Pen(TextBrush, 1), new Point(nameField.Left, nameField.Bottom - 2), new Point(nameField.Right, nameField.Bottom - 2));
            if (v.Tool == Tool.LlamaSwap) SwapStatus(16 + fn.Width, y, h);
            if (two) { y += h; Links(y); }
            y += h;
            // Fehler auch bei installierten Werkzeugen zeigen – sonst sieht ein fehlgeschlagener GitHub-Abgleich aus wie „aktuell“
            if (v.Error != null && !missing)
                TextLine(v.Error, null, Dimmed, FSmall);
        }
    }

    /// <summary>
    /// Eigene Programme (Manager, Chat, Translate) über den Werkzeugen: installierte Version, bei neuer Version im Release
    /// „→ Version (Release)“. Ein Klick auf die Zeile öffnet die Release-Seite auf GitHub.
    /// </summary>
    private void ProgramVersions()
    {
        if (z.Programs.Count == 0 && z.ProgramsError == null) return;
        double h = LineHeight(FText) + 2;
        foreach (ProgramRow p in z.Programs)
        {
            double rightX = width - 16;
            if (p.Newer != null)
            {
                FormattedText ft = Format("→ " + p.Newer + " (Release)", FText, Red);
                var field = new Rect(rightX - ft.Width, y, ft.Width, h);
                g!.DrawText(ft, new Point(field.X, y + (h - ft.Height) / 2));
                g.DrawLine(new Pen(Red, 1), new Point(field.Left, field.Bottom - 2), new Point(field.Right, field.Bottom - 2));
                releaseFields.Add(field);
                rightX -= ft.Width + 10;
            }
            FormattedText fi = Format(p.Installed ?? "?", FText, p.Newer == null && z.ProgramsError == null ? Green : TextBrush);
            g!.DrawText(fi, new Point(rightX - fi.Width, y + (h - fi.Height) / 2));
            FormattedText fn = Format(p.Name, FText, TextBrush, Math.Max(40, rightX - fi.Width - 26));
            g.DrawText(fn, new Point(16, y + (h - fn.Height) / 2));
            // nur die Texte (Name, Version, „→ … (Release)“) öffnen GitHub, nicht der leere Raum dazwischen (Nutzer 12.12.2026)
            releaseFields.Add(new Rect(16, y, fn.Width, h));
            releaseFields.Add(new Rect(rightX - fi.Width, y, fi.Width, h));
            y += h;
        }
        if (z.ProgramsError != null) TextLine(z.ProgramsError, null, Dimmed, FSmall);
        y += 6;   // Abstand zu den Werkzeugen
    }

    // ------------------------------------------------------------------ Klicks auf "→ installieren / Update"

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (hover?.A == ToolAction.OpenRepo) InvalidateVisual();   // Unterstrich am Namen ausblenden
        hover = null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point p = e.GetPosition(this);
        var hit = updateFields.Where(f => f.Field.Contains(p)).Select(f => ((Tool, ToolAction)?)(f.W, f.A)).FirstOrDefault();
        bool onRestart = restartLink.Contains(p);
        bool onRelease = hit == null && releaseFields.Any(f => f.Contains(p));
        Cursor = hit != null || onRestart || onRelease ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        if (onRelease != overRelease)
        {
            overRelease = onRelease;
            ToolTip.SetTip(this, onRelease ? Lang.T("status.openTheLatestRelease") : null);
            ToolTip.SetIsOpen(this, onRelease);
        }
        if (onRelease) return;
        if (onRestart != overRestart)
        {
            overRestart = onRestart;
            ToolTip.SetTip(this, onRestart ? Lang.T("status.restartLlamaSwapNow") : null);
            ToolTip.SetIsOpen(this, onRestart);
        }
        if (onRestart) return;
        if (hit != hover)
        {
            bool repaint = hit?.Item2 == ToolAction.OpenRepo || hover?.A == ToolAction.OpenRepo;
            hover = hit;
            if (repaint) InvalidateVisual();   // Unterstrich am Namen ein- bzw. ausblenden
            ToolTip.SetTip(this, hit is (Tool w, ToolAction a)
                ? a switch
                {
                    ToolAction.Uninstall => Updater.ToolName(w) + Lang.T("status.uninstallDots"),
                    ToolAction.DeleteOld => Lang.T("status.deleteOldVersionsOf") + Updater.ToolName(w) + Lang.T("status.text"),
                    ToolAction.Update when z.Versions.FirstOrDefault(x => x.Tool == w) is { RestOnly: true, Rest.Details: { Length: > 0 } details } => details,
                    ToolAction.Rollback => Updater.ToolName(w) + Lang.T("status.resetTo")
                        + (z.Versions.FirstOrDefault(x => x.Tool == w)?.Previous ?? Lang.T("manager.theOldVersion")) + Lang.T("status.text3"),
                    ToolAction.OpenRepo => Lang.T("status.openTheGithubPage") + Updater.ToolName(w) + Lang.T("status.text2"),
                    _ => null,
                }
                : null);
            ToolTip.SetIsOpen(this, ToolTip.GetTip(this) != null);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Point p = e.GetPosition(this);
        if (restartLink.Contains(p)) { RestartSwapClicked?.Invoke(); return; }
        if (releaseFields.Any(f => f.Contains(p))) { Shell.Open(Updater.ReleaseUrl); return; }
        foreach (var (field, w, a) in updateFields)
            if (field.Contains(p))
            {
                if (a == ToolAction.OpenRepo) { Shell.Open(Updater.RepoUrl(w)); return; }
                (a switch
                {
                    ToolAction.Uninstall => UninstallClicked, ToolAction.DeleteOld => DeleteOldClicked,
                    ToolAction.Rollback => RollbackClicked, _ => UpdateClicked,
                })?.Invoke(w);
                return;
            }
    }

    // ------------------------------------------------------------------ Bausteine

    private static FormattedText Format(string text, double size, IBrush brush, double maxWidth = double.PositiveInfinity, bool semiBold = false)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, semiBold ? SemiBold : Regular, size, brush)
        {
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        if (double.IsFinite(maxWidth)) ft.MaxTextWidth = Math.Max(10, maxWidth);
        return ft;
    }

    private static double LineHeight(double size) => Format("Ag", size, TextBrush).Height;

    private void Section(string title)
    {
        y += 12;
        FormattedText ft = Format(title.ToUpperInvariant(), FTitle, Accent, width - 32, semiBold: true);
        g!.DrawText(ft, new Point(16, y));
        y += ft.Height;
        g.DrawLine(new Pen(Border, 1), new Point(16, y + 2.5), new Point(width - 16, y + 2.5));
        y += 6;
    }

    /// <summary>Zeile mit Name, Zustandspunkt samt Text (wie bei llama-swap) und grauem Zusatz rechts.</summary>
    private void StatusLine(string name, IBrush color, string status, string? note = null)
    {
        double h = LineHeight(FText) + 2;
        // gemeinsame Spalte: die Punkte aller Zeilen stehen untereinander
        double column = new[] { "ComfyUI", "ComfyUI-MCP", Lang.T("status.searxngName") }.Max(t => Format(t, FText, TextBrush).Width);
        FormattedText fn = Format(name, FText, TextBrush);
        g!.DrawText(fn, new Point(16, y + (h - fn.Height) / 2));
        const double d = 9;
        double x = 16 + column + 10;
        g.DrawEllipse(color, null, new Rect(x, y + (h - d) / 2, d, d));
        x += d + 5;
        FormattedText fs = Format(status, FSmall, color);
        g.DrawText(fs, new Point(x, y + (h - fs.Height) / 2));
        if (note != null)
        {
            FormattedText fr = Format(note, FSmall, Dimmed, Math.Max(10, width - 16 - x - fs.Width - 10));
            g.DrawText(fr, new Point(width - 16 - fr.Width, y + (h - fr.Height) / 2));
        }
        y += h;
    }

    private void TextLine(string left, string? right, IBrush color, double size = FText, IBrush? rightColor = null)
    {
        double h = LineHeight(size) + 2;
        double rightWidth = 0;
        if (!string.IsNullOrEmpty(right))
        {
            FormattedText fr = Format(right, size, rightColor ?? color);
            rightWidth = fr.Width;
            g!.DrawText(fr, new Point(width - 16 - rightWidth, y + 1));
        }
        double w = width - 32 - (rightWidth > 0 ? rightWidth + 10 : 0);
        g!.DrawText(Format(left, size, color, w), new Point(16, y + 1));
        y += h;
    }

    private void Bar(string name, double share, string val, IBrush? color = null)
    {
        share = Math.Clamp(double.IsFinite(share) ? share : 0, 0, 1);
        double h = LineHeight(FText) + 4;
        const double nameWidth = 58, valueWidth = 130;
        FormattedText fn = Format(name, FText, Dimmed, nameWidth);
        g!.DrawText(fn, new Point(16, y + (h - fn.Height) / 2));
        FormattedText fv = Format(val, FText, TextBrush, valueWidth);
        g.DrawText(fv, new Point(width - 16 - fv.Width, y + (h - fv.Height) / 2));

        double x0 = 16 + nameWidth, x1 = width - 16 - valueWidth - 10;
        double bh = 8, by = y + (h - bh) / 2;
        IBrush c = color ?? (share >= 0.92 ? Red : share >= 0.75 ? Yellow : Green);   // Ampel, unabhängig vom Akzent
        IBrush track = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light ? Border : Surface;   // hell: Surface wäre weiß auf hellem Grund
        g.DrawRectangle(track, null, new Rect(x0, by, Math.Max(0, x1 - x0), bh));
        g.DrawRectangle(c, null, new Rect(x0, by, Math.Max(0, (x1 - x0) * share), bh));
        y += h;
    }
}
