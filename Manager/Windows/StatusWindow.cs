namespace Local_AI_Manager;

/// <summary>Kleines Statusfenster. Alles wird selbst gezeichnet (dunkel, ohne Flackern).</summary>
internal sealed class StatusWindow : Form
{
    private const TextFormatFlags AlignLeft = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                                          TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
    private const TextFormatFlags AlignRight = TextFormatFlags.Right | TextFormatFlags.VerticalCenter |
                                           TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

    private readonly Font fHeader = new("Segoe UI Semibold", 13f);
    private readonly Font fTitle = new("Segoe UI Semibold", 9.75f);
    private readonly Font fText = new("Segoe UI", 9.5f);
    private readonly Font fSmall = new("Segoe UI", 8.5f);
    private AppState z = new();

    // Zeichen-Position
    private Graphics? g;
    private int y, width;

    // Leiste unten: Modell auswählen und vorladen
    private readonly LinkLabel repoLink = new(), websiteLink = new();
    private readonly Panel strip = new() { Dock = DockStyle.Bottom, BackColor = ThemeColors.Background };
    private readonly ThemedComboBox selection = new();
    private readonly Button load = new() { Text = Lang.T("images.load") };
    private readonly Button unload = new() { Text = Lang.T("status.unload") };

    // Kopfzeile: Chat starten und Modelle verwalten (rechts neben dem Titel)
    private readonly Button chat = new() { Text = "Chat" };
    private readonly Button models2 = new() { Text = Lang.T("images.models") };
    private readonly Button images = new() { Text = "ComfyUI" };
    private readonly Button translate = new() { Text = "Translate" };

    /// <summary>Klick auf "Chat".</summary>
    public event Action? ChatClicked;

    /// <summary>Klick auf "Modelle" (Modelle verwalten: llama.cpp, Strata, exllamav3).</summary>
    public event Action? ModelsClicked;

    /// <summary>Klick auf "ComfyUI" (Rezepte, Modelle, Figuren und Extras verwalten).</summary>
    public event Action? ImagesClicked;

    /// <summary>Klick auf "Translate" (Local AI Translate starten bzw. nach vorn holen).</summary>
    public event Action? TranslateClicked;

    /// <summary>Klick auf eine rote neue Version: Werkzeug aktualisieren.</summary>
    public event Action<Tool>? UpdateClicked;

    /// <summary>Klick auf ✕: Werkzeug deinstallieren.</summary>
    public event Action<Tool>? UninstallClicked;

    /// <summary>Klick auf „alt löschen“: alte Versionen (…_alt) des Werkzeugs löschen.</summary>
    public event Action<Tool>? DeleteOldClicked;

    /// <summary>Klick auf „→ … (Downgrade)“: alte Version zurückspielen.</summary>
    public event Action<Tool>? RollbackClicked;
    private readonly List<(Rectangle Field, Tool W, ToolAction A)> updateFields = new();
    private readonly List<Rectangle> releaseFields = new();   // Namen der eigenen Programme: Klick öffnet die Release-Seite
    private int overRelease = -1;   // Index des Namens unter der Maus (Unterstrich wie bei den Werkzeugen), -1 = keiner
    private readonly ToolTip tip = new();
    private (Tool W, ToolAction A)? hover;
    private bool overImages;
    private static readonly string NoComfy = Lang.T("status.comfyuiIsNotInstalled");

    /// <summary>Klick auf „jetzt neu starten“: vorgemerkten Neustart von llama-swap sofort ausführen.</summary>
    public event Action? RestartSwapClicked;
    private Rectangle restartLink;   // Feld von „jetzt neu starten“ (leer = nicht gezeigt)
    private readonly List<(Rectangle Field, string Key)> programUpdateFields = new();   // „→ … (Update)“ je eigenem Programm
    private bool overRestart;

    /// <summary>Klick auf „→ … (Update)“ eines eigenen Programms (Schlüssel manager, chat, translate).</summary>
    public event Action<string>? ProgramUpdateClicked;

    /// <summary>Klick auf "Laden" bzw. "Entladen" mit der Modell-ID.</summary>
    public event Action<string>? LoadClicked;
    public event Action<string>? UnloadClicked;

    public StatusWindow(ContextMenuStrip menu, Icon icon)
    {
        Text = AppInfo.Title;
        Icon = icon;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = ThemeColors.Background;
        ForeColor = ThemeColors.Text;
        DoubleBuffered = true;
        ContextMenuStrip = menu;
        AutoScaleMode = AutoScaleMode.None;   // skaliert wird beim Zeichnen über DeviceDpi
        ClientSize = new Size(S(520), S(420));
        SetStyle(ControlStyles.ResizeRedraw, true);

        foreach (Button b in new[] { load, unload, chat, models2, images, translate })
        {
            b.FlatStyle = FlatStyle.Flat;
            b.Padding = Padding.Empty;
            b.TextAlign = ContentAlignment.MiddleCenter;
            b.BackColor = ThemeColors.AccentDark;
            b.ForeColor = ThemeColors.Text;
            b.FlatAppearance.BorderColor = ThemeColors.Accent;
            b.Cursor = Cursors.Hand;
        }
        unload.BackColor = chat.BackColor = models2.BackColor = images.BackColor = translate.BackColor = ThemeColors.Surface;
        unload.FlatAppearance.BorderColor = chat.FlatAppearance.BorderColor = models2.FlatAppearance.BorderColor = images.FlatAppearance.BorderColor =
            translate.FlatAppearance.BorderColor = ThemeColors.Border;
        chat.Click += (_, _) => ChatClicked?.Invoke();
        models2.Click += (_, _) => ModelsClicked?.Invoke();
        images.Click += (_, _) => ImagesClicked?.Invoke();
        translate.Click += (_, _) => TranslateClicked?.Invoke();
        Controls.Add(chat);
        Controls.Add(models2);
        Controls.Add(images);
        Controls.Add(translate);
        selection.DrawItem += DrawSelection;
        load.Click += (_, _) => { if (selection.SelectedItem is ModelEntry m) LoadClicked?.Invoke(m.Id); };
        unload.Click += (_, _) => { if (selection.SelectedItem is ModelEntry m) UnloadClicked?.Invoke(m.Id); };
        selection.SelectedIndexChanged += (_, _) => CheckButtons();
        // dezente Links ganz unten: Projekt auf GitHub und Webseite des Autors
        foreach (var (text, url, link) in new[] { (Lang.T("status.project"), AppInfo.RepoUrl, repoLink), ("Fototour und Technik", AppInfo.WebsiteUrl, websiteLink) })
        {
            link.Text = text;
            link.AutoSize = true;
            link.LinkColor = ThemeColors.Dimmed;
            link.ActiveLinkColor = ThemeColors.Text;
            link.LinkBehavior = LinkBehavior.HoverUnderline;
            link.Cursor = Cursors.Hand;
            string target = url;
            link.LinkClicked += (_, _) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); } catch { } };
        }
        strip.Controls.AddRange(new Control[] { selection, load, unload, repoLink, websiteLink });
        Controls.Add(strip);
        ArrangeStrip();
        Skin.Apply(this);   // Form (Rund/Eckig) für Knöpfe und Auswahl
    }

    private void ArrangeStrip()
    {
        int margin = S(16), gap = S(8), bb = S(84), h = S(32);
        strip.Height = h + S(24) + S(18);   // unten eine Zeile für die Links
        selection.Font = fText;
        selection.SetHeight(h);
        load.Font = unload.Font = fText;
        int w = ClientSize.Width;
        unload.SetBounds(w - margin - bb, S(8), bb, h);
        load.SetBounds(w - margin - 2 * bb - gap, S(8), bb, h);
        selection.SetBounds(margin, S(8), Math.Max(S(80), load.Left - gap - margin), h);
        repoLink.Font = websiteLink.Font = fSmall;
        int linkY = S(8) + h + S(10);
        repoLink.Location = new Point(margin, linkY);
        websiteLink.Location = new Point(w - margin - websiteLink.PreferredSize.Width, linkY);   // Projekt links, Webseite rechts

        // "Chat", "Modelle", "ComfyUI" und "Translate" in der Kopfzeile hinter dem Titel: gleich breit, gleich hoch wie Laden/Entladen,
        // senkrecht mittig zum Titel (Titel wird in Kopf() bei y = S(12) gezeichnet)
        chat.Font = models2.Font = images.Font = translate.Font = fText;
        Size title = TextRenderer.MeasureText("Local AI Manager", fHeader);
        int kb = new[] { chat, models2, images, translate }.Max(b => TextRenderer.MeasureText(b.Text, fText).Width) + S(20);
        int ky = S(12) + (title.Height - h) / 2;
        chat.SetBounds(margin + title.Width + S(4), ky, kb, h);
        models2.SetBounds(chat.Right + S(6), ky, kb, h);
        images.SetBounds(models2.Right + S(6), ky, kb, h);
        translate.SetBounds(images.Right + S(6), ky, kb, h);
    }

    /// <summary>Modellliste für die Auswahl aktualisieren (Auswahl bleibt erhalten).</summary>
    public void SetModels(IReadOnlyList<ModelEntry> models2)
    {
        string? selected = (selection.SelectedItem as ModelEntry)?.Id;
        // Id und Name vergleichen (record): sonst bliebe nach dem Umbenennen der alte Name stehen
        if (selection.Items.Cast<ModelEntry>().SequenceEqual(models2)) return;
        selection.BeginUpdate();
        selection.Items.Clear();
        foreach (ModelEntry m in models2) selection.Items.Add(m);
        int i = models2.ToList().FindIndex(m => m.Id == selected);
        selection.SelectedIndex = i >= 0 ? i : (models2.Count > 0 ? 0 : -1);
        selection.EndUpdate();
        CheckButtons();
    }

    private void CheckButtons()
    {
        string? id = (selection.SelectedItem as ModelEntry)?.Id;
        RunningModel? run = id == null ? null : z.Models.FirstOrDefault(m => m.Id == id);
        load.Enabled = id != null && z.SwapRunning && run is not { Ready: true };
        unload.Enabled = run != null;
        images.Enabled = !z.ComfyMissing;   // ohne ComfyUI gibt es keine Bilder und Rezepte
        load.Text = run is { Switching: true } ? Lang.T("status.loading") : run is { Ready: true } ? Lang.T("status.loaded") : Lang.T("images.load");
    }

    private void DrawSelection(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool marked = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
        Skin.FillItem(e.Graphics, e.Bounds, this, marked, ThemeColors.Surface);
        if (selection.Items[e.Index] is not ModelEntry m) return;
        bool loaded = z.Models.Any(x => x.Id == m.Id);
        Rectangle r = Rectangle.Inflate(e.Bounds, -S(4), 0);
        TextRenderer.DrawText(e.Graphics, (loaded ? "●  " : "") + m, e.Font ?? fText, r,
                              loaded ? ThemeColors.Green : ThemeColors.Text, AlignLeft);
    }

    private int S(float v) => (int)Math.Round(v * DeviceDpi / 96f);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Dwm.TitleBar(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;   // nur ausblenden, das Tray-Programm läuft weiter
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ArrangeStrip();
        Invalidate();
    }

    public void PositionBottomRight()
    {
        Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(wa.Right - Width - S(12), wa.Bottom - Height - S(12));
    }

    public void Display(AppState updated)
    {
        z = updated;
        CheckButtons();
        selection.Invalidate();
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            fHeader.Dispose(); fTitle.Dispose(); fText.Dispose(); fSmall.Dispose(); tip.Dispose();
        }
        base.Dispose(disposing);
    }

    // ------------------------------------------------------------------ Zeichnen

    protected override void OnPaint(PaintEventArgs e)
    {
        g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        width = ClientSize.Width;
        y = S(12);
        restartLink = Rectangle.Empty;
        programUpdateFields.Clear();

        Header();
        Models();
        Utilization();
        Images();
        TextModels();
        Services();
        Versions();

        y += S(8);
        Section(Lang.T("status.preloadModel"));
        g = null;

        // Höhe an den Inhalt anpassen (wächst nach oben, damit das Fenster am Rand bleibt)
        int wanted = y + strip.Height;   // Platz für die Leiste unten
        if (Math.Abs(wanted - ClientSize.Height) > S(2))
        {
            int bottom = Bottom;
            ClientSize = new Size(ClientSize.Width, wanted);
            if (Visible) Top = bottom - Height;
        }
    }

    private void Header()
    {
        int height = TextRenderer.MeasureText("Ag", fHeader).Height;
        TextRenderer.DrawText(g!, "Local AI Manager", fHeader, new Rectangle(S(16), y, width * 2 / 3, height), ThemeColors.Text, AlignLeft);
        y += height + S(2);

        if (z.KeyMissing)
            TextLine(Lang.T("status.apiKeyMissingSetx"), null, ThemeColors.Red, fSmall);
    }

    private void Models()
    {
        Section(Lang.T("status.modelsLlamaSwap"));
        if (!z.SwapRunning)
        {
            TextLine(z.SwapStarting ? Lang.T("status.llamaSwapIsStarting") : Lang.T("status.llamaSwapIsOff"), null, z.SwapStarting ? ThemeColors.Yellow : ThemeColors.Dimmed);
            return;
        }
        if (z.Models.Count == 0)
            TextLine(Lang.T("status.noModelLoadedGraphics"), null, ThemeColors.Dimmed);
        foreach (RunningModel m in z.Models)
        {
            Color c = m.Ready ? ThemeColors.Green : m.Switching ? ThemeColors.Yellow : ThemeColors.Dimmed;
            TextLine("●  " + m.DisplayName, m.StatusText, ThemeColors.Text, fText, c);
        }
        // Modelle fehlender Teile bietet llama-swap nicht an (config.aktiv.yaml) – nach Grund zusammengefasst
        // „ComfyUI fehlt“ nicht: das steht schon in der Werkzeugliste (ComfyUI nicht installiert)
        foreach (var groupName in z.Hidden.Select(a => (Id: a[..Math.Max(0, a.IndexOf(" ("))], Reason: a[(a.IndexOf(" (") + 2)..].TrimEnd(')')))
                                            .Where(a => a.Reason != Lang.T("setup.comfyuiMissing")).GroupBy(a => a.Reason))
            TextLine(Lang.T("status.hiddenGroup", groupName.Key) + string.Join(", ", groupName.Select(a => a.Id)), null, ThemeColors.Dimmed, fSmall);
        if (z.SwapRestartPending) RestartPending();
    }

    /// <summary>Neue/geänderte Modelle warten auf den Neustart von llama-swap: Grund und Link „jetzt neu starten“.</summary>
    private void RestartPending()
    {
        string link = Lang.T("status.restartNow");
        int h = TextRenderer.MeasureText("Ag", fSmall).Height + S(2);
        Size gl = TextRenderer.MeasureText(link, fSmall);
        restartLink = new Rectangle(width - S(16) - gl.Width, y, gl.Width, h);
        TextRenderer.DrawText(g!, link, fSmall, restartLink, ThemeColors.Yellow, AlignRight);
        using (var p = new Pen(ThemeColors.Yellow, 1))
            g!.DrawLine(p, restartLink.Left, restartLink.Bottom - S(3), restartLink.Right, restartLink.Bottom - S(3));
        string text = Lang.T("status.newChangedModelsRestart") + (z.SwapRestartWaitingFor is string why ? $" ({why})" : "");
        TextRenderer.DrawText(g!, text, fSmall, new Rectangle(S(16), y, Math.Max(10, restartLink.Left - S(26)), h), ThemeColors.Yellow,
                              AlignLeft | TextFormatFlags.EndEllipsis);
        y += h;
    }

    private void Utilization()
    {
        // Aufbau: Prozessor-Kopfzeile (Name · °C · W), CPU, NPU, RAM; dann je Grafik Kopfzeile, GPU, VRAM.
        // NVIDIA aus nvidia-smi, andere Hersteller (z. B. Radeon 860M: VRAM = zugewiesener Speicher) aus Sensors.
        Section(Lang.T("status.utilization"));
        SensorReading s = z.Sensors;
        if (s.CpuName != null) TextLine(DeviceHeader(s.CpuName, s.CpuTemperature, s.CpuWatt), null, ThemeColors.Dimmed, fSmall);
        Bar("CPU", (z.CpuPercent ?? 0) / 100.0, z.CpuPercent is double cpu ? $"{cpu:0} %" : "…");
        if (s.NpuLoad is int npu) Bar("NPU", npu / 100.0, $"{npu} %");
        double ram = z.RamTotalGb > 0 ? z.RamUsedGb / z.RamTotalGb : 0;
        Bar("RAM", ram, $"{z.RamUsedGb:0.0} / {z.RamTotalGb:0} GB");
        var gpus = new List<GpuInfo>();
        if (z.Gpu is GpuInfo nvidia) gpus.Add(nvidia);
        gpus.AddRange(s.Gpus);
        foreach (GpuInfo gpu in gpus)
        {
            y += S(4);
            TextLine(DeviceHeader(gpu.Name.Replace("NVIDIA ", ""), gpu.Temperature, gpu.Watt), null, ThemeColors.Dimmed, fSmall);
            Bar("GPU", gpu.Last / 100.0, $"{gpu.Last} %");
            if (gpu.VramTotalMb > 0)
                Bar("VRAM", (double)gpu.VramUsedMb / gpu.VramTotalMb, $"{gpu.VramUsedMb / 1024.0:0.0} / {gpu.VramTotalMb / 1024.0:0.#} GB");
        }
        if (z.Gpu == null && z.GpuMissing)
            TextLine(Hardware.HasNvidia ? Lang.T("status.graphicsCardNvidiaSmi")
                     : (gpus.Count == 0 ? $"{Hardware.Summary()}   ·   " : "") + $"llama.cpp: {Hardware.BackendName(Hardware.WantedBackend)}", null, ThemeColors.Dimmed, fSmall);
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
            StatusLine("ComfyUI", ThemeColors.Dimmed, Lang.T("status.notInstalledOptional"));
        else if (cm == null && z.Mcp is { Running: true })
            StatusLine("ComfyUI", ThemeColors.Yellow, Lang.T("status.startingFreeingGpu"));
        else if (cm == null)
            StatusLine("ComfyUI", ThemeColors.Dimmed, Lang.T("status.off"), Lang.T("status.startsWithNextImage"));
        else if (!cm.Ready)
            StatusLine("ComfyUI", ThemeColors.Yellow, cm.StatusText);
        else if (c is { Computing: true })
            StatusLine("ComfyUI", ThemeColors.Blue, Lang.T("status.computing"));
        else
            StatusLine("ComfyUI", ThemeColors.Green, Lang.T("status.ready"), c != null ? Lang.T("status.waitingForJobs") : null);

        if (c != null)
        {
            // Auftrag des ComfyUI-MCP: oben der ganze Auftrag (Teil x/N), darunter der laufende Teil
            if (c.Computing && c.Parts > 0)
                Bar(Lang.T("status.total"), c.Done, Lang.T("status.part012", c.Part, c.Parts, c.Done * 100), ThemeColors.Blue);
            if (c.Computing && c.Step is int s && c.Max is int mx && mx > 0)
                Bar(Lang.T("status.step"), (double)s / mx, $"{s} / {mx}" + (c.Parts > 0 ? (c.Tiles > 1 ? Lang.T("status.tile", c.Tile, c.Tiles) : "")
                                                                 : c.Pass > 1 ? Lang.T("status.pass", c.Pass) : ""), ThemeColors.Blue);
            if (c.Queued > 0)
                TextLine(Lang.T("status.queue0MoreJob", c.Queued), null, ThemeColors.Text, fSmall);
        }

        // Rezept aus comfy-mcp
        McpState? r = z.Mcp;
        if (r == null) return;
        y += S(4);
        if (r.Running)
        {
            TextLine(Lang.T("status.recipe") + r.Recipe, Lang.T("status.running2") + TimeText.Duration(DateTime.Now - r.Start), ThemeColors.Accent, fText, ThemeColors.Accent);
        }
        else if (r.State == "done")
        {
            string duration = r.End is DateTime end ? $"{(int)(end - r.Start).TotalSeconds} s" : "";
            TextLine(Lang.T("status.last") + r.Recipe, $"{duration}  ·  {TimeText.Ago(r.End ?? r.Start)}", ThemeColors.Text, fText, ThemeColors.Dimmed);
        }
        else if (r.State == "error")
        {
            TextLine(Lang.T("status.error") + r.Recipe, TimeText.Ago(r.End ?? r.Start), ThemeColors.Red, fText, ThemeColors.Dimmed);
            if (!string.IsNullOrEmpty(r.Error)) TextLine(r.Error, null, ThemeColors.Red, fSmall);
        }
        else if (r.Hung)
        {
            TextLine(Lang.T("status.recipe") + r.Recipe, Lang.T("status.noResponse"), ThemeColors.Yellow, fText, ThemeColors.Yellow);
        }

        if (r.Models.Length > 0) TextLine(Lang.T("status.model") + string.Join(", ", r.Models), null, ThemeColors.Dimmed, fSmall);
        var extra = new List<string>();
        if (r.Loras.Length > 0) extra.Add("LoRA: " + string.Join(", ", r.Loras));
        if (!string.IsNullOrEmpty(r.Style) && r.Style != "ohne") extra.Add(Lang.T("status.style") + r.Style);
        if (!string.IsNullOrEmpty(r.Character) && r.Character != "keine") extra.Add(Lang.T("status.character") + r.Character);
        if (extra.Count > 0) TextLine(string.Join("   ·   ", extra), null, ThemeColors.Dimmed, fSmall);
        var info = new List<string>();
        if (!string.IsNullOrEmpty(r.Size)) info.Add(r.Size.Replace("Groesse ", ""));
        if (!string.IsNullOrEmpty(r.Seed)) info.Add("Seed " + r.Seed);
        if (info.Count > 0) TextLine(string.Join("   ·   ", info), null, ThemeColors.Dimmed, fSmall);
    }

    /// <summary>Dauerdienste neben ComfyUI: ComfyUI-MCP (Bildwerkzeuge) und SearXNG (Websuche des Chats).</summary>
    private void Services()
    {
        Section(Lang.T("status.services"));
        const string mcp = "ComfyUI-MCP";
        if (z.ComfyMissing)
            StatusLine(mcp, ThemeColors.Dimmed, Lang.T("status.off"), Lang.T("status.comfyuiMissing"));
        else if (z.McpServiceError != null)
            ServiceError(mcp, ImageMcp.Port, z.McpServiceError);
        else if (z.McpServiceReady)
            StatusLine(mcp, ThemeColors.Green, Lang.T("status.ready"), Lang.T("status.portNumber", ImageMcp.Port));
        else if (z.McpServiceRunning)
            StatusLine(mcp, ThemeColors.Yellow, Lang.T("status.starting"), Lang.T("status.portNumber", ImageMcp.Port));
        else
            StatusLine(mcp, ThemeColors.Red, Lang.T("status.off"), Lang.T("status.startsWithSwap"));

        // Suchdienst für den Chat (läuft mit dem Manager, sobald installiert)
        if (!Updater.Exists(Tool.SearXng)) return;
        string search = Lang.T("status.searxngName");
        if (z.SearchError != null)
            ServiceError(search, SearXng.Port, z.SearchError);
        else if (z.SearchReady)
            StatusLine(search, ThemeColors.Green, Lang.T("status.ready"), Lang.T("status.portNumber", SearXng.Port));
        else
            StatusLine(search, ThemeColors.Yellow, Lang.T("status.starting"), Lang.T("status.portNumber", SearXng.Port));
    }

    private void ServiceError(string name, int port, string error)
    {
        StatusLine(name, ThemeColors.Red, Lang.T("status.failed"), Lang.T("status.portNumber", port));
        TextLine(error, null, ThemeColors.Red, fSmall);
    }

    private void TextModels()
    {
        if (z.TextLive is TextLive l)
        {
            Section(Lang.T("status.textRunning"));
            string status = l.Phase == Lang.T("status.answer") ? Lang.T("status.writing") : Lang.T("status.readingThePrompt");
            if (l.QueueCount > 0) status += Lang.T("status.waiting", l.QueueCount);
            TextLine(l.Model, status, ThemeColors.Text, fText, ThemeColors.Accent);

            if (l.PromptTotal is int total && total > 0)
            {
                if (l.Phase == Lang.T("status.answer") || l.PromptRead is int)
                {
                    int readBytes = l.Phase == Lang.T("status.answer") ? total : Math.Min(l.PromptRead ?? 0, total);
                    Bar("Prompt", (double)readBytes / total, $"{readBytes:N0} / {total:N0}", ThemeColors.Blue);
                }
                else TextLine("Prompt", $"{total:N0} Token", ThemeColors.Dimmed, fText, ThemeColors.Text);   // Fortschritt liefert die Engine nicht
            }
            var prompt = new List<string>();
            if (l.PromptTokS is double ps) prompt.Add((l.Phase == Lang.T("status.answer") ? Lang.T("status.approx") : "") + $"{ps:N0} Token/s");
            if (l.Reused > 0) prompt.Add(Lang.T("status.0N0FromCache", l.Reused));
            if (prompt.Count > 0) TextLine(Lang.T("status.readPrompt"), string.Join("  ·  ", prompt), ThemeColors.Dimmed, fSmall, ThemeColors.Text);

            if (l.Phase == Lang.T("status.answer"))
                TextLine(Lang.T("status.answer0N0Tokens", l.Generated), l.TokS is double ts ? $"{ts:0.0} Token/s" : "…",
                      ThemeColors.Text, fText, ThemeColors.Accent);
            var info = new List<string>();
            if (l.TokSAverage is double medium) info.Add(Lang.T("status.average000", medium));
            if (l.Seconds is double sec) info.Add(Lang.T("status.running2") + TimeText.Duration(TimeSpan.FromSeconds(sec)));
            if (info.Count > 0) TextLine(string.Join("   ·   ", info), null, ThemeColors.Dimmed, fSmall);
            return;
        }

        Section(Lang.T("status.textLastRequest"));
        if (z.TextLast is TextLast e)
        {
            TextLine(e.Model, TimeText.Ago(e.End), ThemeColors.Text, fText, ThemeColors.Dimmed);
            string prompt = Lang.T("status.readPrompt0N0", e.PromptTokens);
            if (e.Reused > 0) prompt += Lang.T("status.0N0FromCache2", e.Reused);
            if (e.PromptSec is double ps) prompt += $"  ·  {ps:0.0} s";
            TextLine(prompt, e.PromptTokS is double pts ? $"{pts:N0} Token/s" : "–", ThemeColors.Dimmed, fSmall, ThemeColors.Text);
            string response = Lang.T("status.answer0N0Tokens", e.Output);
            if (e.ResponseSec is double responseSec) response += $"  ·  {responseSec:0.0} s";
            TextLine(response, e.TokS is double ts ? $"{ts:0.0} Token/s" : "–", ThemeColors.Dimmed, fText, ThemeColors.Accent);
        }
        else if (z.TokenUnavailable)
            TextLine(Lang.T("status.llamaSwapReturnsNo"), null, ThemeColors.Dimmed, fSmall);
        else
            TextLine(z.SwapRunning ? Lang.T("status.noRequestYet") : "–", null, ThemeColors.Dimmed);
    }

    /// <summary>Breite, die <see cref="SwapStatus"/> rechts neben dem Namen belegt (für die Spalten der Versionen).</summary>
    private int SwapStatusWidth() => S(10) + S(9) + S(5) + TextRenderer.MeasureText(Lang.T("status.starting"), fSmall).Width;

    /// <summary>Zustand von llama-swap als Punkt und Text rechts neben dem Namen (Zeile „llama-swap“ unter Versionen).</summary>
    private void SwapStatus(int nameRight, int rowY, int h)
    {
        Color color = ThemeColors.From(z.Led);
        string status = z.Led switch
        {
            Led.Red => Lang.T("status.off"),
            Led.Yellow => z.SwapRunning ? Lang.T("status.loading") : Lang.T("status.starting"),
            Led.Blue => Lang.T("status.computing"),
            _ => Lang.T("status.ready"),
        };
        int d = S(9);
        int x = nameRight + S(10);
        using (var b = new SolidBrush(color))
            g!.FillEllipse(b, x, rowY + (h - d) / 2, d, d);
        Size gs = TextRenderer.MeasureText(status, fSmall);
        TextRenderer.DrawText(g!, status, fSmall, new Rectangle(x + d + S(5), rowY, gs.Width, h), color, AlignLeft);
    }

    private void Versions()
    {
        Section(Lang.T("status.versions"));
        updateFields.Clear();
        releaseFields.Clear();
        if (z.Versions.Count == 0 || z.VersionsChecked == DateTime.MinValue)
        {
            // llama-swap mit Zustand auch während der Prüfung zeigen
            int hs = TextRenderer.MeasureText("Ag", fText).Height + S(2);
            TextRenderer.DrawText(g!, "llama-swap", fText, new Rectangle(S(16), y, S(110), hs), ThemeColors.Text, AlignLeft);
            SwapStatus(S(16) + TextRenderer.MeasureText("llama-swap", fText).Width, y, hs);
            y += hs;
            TextLine(Lang.T("status.checking"), null, ThemeColors.Dimmed, fSmall);
            return;
        }
        ProgramVersions();
        int h = TextRenderer.MeasureText("Ag", fText).Height + S(2);
        bool idle = z.UpdateRunning == null;
        // erst messen: je Zeile Version, Aktionen (links nach rechts), „alt löschen“, ✕ – dann Zeilen planen (VersionColumns)
        var rows = z.Versions.Select(v =>
        {
            bool missing = !Updater.Exists(v.Tool), running = z.UpdateRunning == v.Tool;
            var actions = new List<(string Text, Font Font, Color Color, ToolAction? Action, bool Underline)>();
            if (running)
                actions.Add((z.UpdateText ?? Lang.T("status.updating"), fSmall, ThemeColors.Yellow, null, false));
            else if (v.IsNew != null || missing)
                // fehlendes optionales Werkzeug: Akzentfarbe (kein Fehler); Pflicht-Werkzeug und Update rot
                actions.Add((missing ? Lang.T("status.install") : "→ " + v.IsNew + " (Update)", fText,
                             missing && !Updater.Required(v.Tool) ? ThemeColors.Accent : ThemeColors.Red, ToolAction.Update, true));
            else if (v.RestOnly)   // Programm aktuell, Engines (Strata) bzw. Pakete (ComfyUI) nicht: Klick startet das Update noch einmal
                actions.Add(("→ " + v.RestName + " (Update)", fText, ThemeColors.Red, ToolAction.Update, true));
            // „→ Version (Downgrade)“ (grau), wenn sich die alte Version zurückspielen lässt
            if (!running && Updater.RollbackSource(v.Tool) != null)
                actions.Add(("→ " + (v.Previous != null ? Updater.ShortVersion(v.Previous) : Lang.T("status.oldVersion")) + " (Downgrade)", fText, ThemeColors.Dimmed, ToolAction.Rollback, true));
            string inst = missing ? (Updater.Required(v.Tool) ? Lang.T("images.missing") : "(optional)") : v.Installed ?? "?";
            int name = TextRenderer.MeasureText(v.Name, fText).Width + (v.Tool == Tool.LlamaSwap ? SwapStatusWidth() : 0);
            int action = actions.Sum(a => TextRenderer.MeasureText(a.Text, a.Font).Width) + Math.Max(0, actions.Count - 1) * S(10);
            return (v, missing, inst, actions, old: !running && Updater.OldVersions(v.Tool).Count > 0,
                    remove: !missing && Updater.Uninstallable(v.Tool) && !running,
                    measure: new VersionColumns.Row(name, TextRenderer.MeasureText(inst, fText).Width, action, false, false));
        }).ToList();
        string oldText = Lang.T("status.deleteOld");
        VersionColumns.Plan plan = VersionColumns.Make(
            rows.Select(r => r.measure with { Old = r.old, Remove = r.remove }).ToList(), S(16), width - S(16),
            TextRenderer.MeasureText("✕", fText).Width, TextRenderer.MeasureText(oldText, fSmall).Width, S(10));
        for (int i = 0; i < rows.Count; i++)
        {
            var (v, missing, inst, actions, old, remove, _) = rows[i];
            bool two = plan.TwoLines[i];
            // ✕ = deinstallieren, ganz rechts in der ersten Zeile
            if (remove)
            {
                Size gx = TextRenderer.MeasureText("✕", fText);
                var fx = new Rectangle((int)plan.RemoveLeft, y, gx.Width, h);
                TextRenderer.DrawText(g!, "✕", fText, fx, idle ? ThemeColors.Dimmed : ThemeColors.Border, AlignLeft);
                if (idle) updateFields.Add((fx, v.Tool, ToolAction.Uninstall));
            }
            // von rechts füllen: „alt löschen“, Aktionen, Version – bei zwei Zeilen Version allein in der ersten Zeile
            int lineRight = (int)plan.Right;
            int actionWidth = actions.Sum(a => TextRenderer.MeasureText(a.Text, a.Font).Width) + Math.Max(0, actions.Count - 1) * S(10);
            void Links(int rowY)
            {
                int right = lineRight;
                if (old)
                {
                    Size go = TextRenderer.MeasureText(oldText, fSmall);
                    var fo = new Rectangle(right - go.Width, rowY, go.Width, h);
                    TextRenderer.DrawText(g!, oldText, fSmall, fo, ThemeColors.Dimmed, AlignRight);
                    using (var p = new Pen(ThemeColors.Dimmed, 1))
                        g!.DrawLine(p, fo.Left, fo.Bottom - S(4), fo.Right, fo.Bottom - S(4));
                    if (idle) updateFields.Add((fo, v.Tool, ToolAction.DeleteOld));
                    right -= go.Width + S(10);
                }
                // Aktionen links nach rechts, rechtsbündig vor „alt löschen“; zu lang (Fortschritt): links gekürzt
                int x = Math.Max(S(32), right - actionWidth);
                foreach (var a in actions)
                {
                    int tw = Math.Min(TextRenderer.MeasureText(a.Text, a.Font).Width, Math.Max(S(40), right - x));
                    var field = new Rectangle(x, rowY, tw, h);
                    TextRenderer.DrawText(g!, a.Text, a.Font, field, a.Color, AlignLeft | TextFormatFlags.EndEllipsis);
                    if (a.Underline)
                        using (var p = new Pen(a.Color, 1))
                            g!.DrawLine(p, field.Left, field.Bottom - S(3), field.Right, field.Bottom - S(3));
                    if (idle && a.Action is ToolAction act) updateFields.Add((field, v.Tool, act));
                    x += tw + S(10);
                }
                lineRight = right - (actions.Count > 0 ? actionWidth + S(10) : 0);
            }
            if (!two) Links(y);
            Size gi = TextRenderer.MeasureText(inst, fText);
            int versionRight = two ? (int)plan.Right : lineRight;
            TextRenderer.DrawText(g!, inst, fText, new Rectangle(versionRight - gi.Width, y, gi.Width, h),
                                  missing ? (Updater.Required(v.Tool) ? ThemeColors.Red : ThemeColors.Dimmed)
                                        : v.IsNew == null && !v.RestOnly ? ThemeColors.Green : ThemeColors.Text, AlignRight);
            TextRenderer.DrawText(g!, v.Name, fText, new Rectangle(S(16), y, S(110), h), ThemeColors.Text, AlignLeft);
            int nameWidth = TextRenderer.MeasureText(v.Name, fText).Width;
            var nameField = new Rectangle(S(16), y, nameWidth, h);
            updateFields.Add((nameField, v.Tool, ToolAction.OpenRepo));   // Klick auf den Namen: GitHub-Seite
            if (hover == (v.Tool, ToolAction.OpenRepo))                   // Unterstrich nur, solange die Maus darüber ist
                using (var p = new Pen(ThemeColors.Text, 1))
                    g!.DrawLine(p, nameField.Left, nameField.Bottom - S(3), nameField.Right, nameField.Bottom - S(3));
            if (v.Tool == Tool.LlamaSwap) SwapStatus(S(16) + nameWidth, y, h);
            if (two) { y += h; Links(y); }
            y += h;
            // Fehler auch bei installierten Werkzeugen zeigen – sonst sieht ein fehlgeschlagener GitHub-Abgleich aus wie „aktuell“
            if (v.Error != null && !missing)
                TextLine(v.Error, null, ThemeColors.Dimmed, fSmall);
        }
    }

    /// <summary>
    /// Eigene Programme (Manager, Chat, Translate) über den Werkzeugen, bedient wie diese: installierte Version, bei neuer
    /// Version im Release „→ Version (Update)“ – Klick aktualisiert dieses Programm; Klick auf den Namen öffnet die Release-Seite.
    /// </summary>
    private void ProgramVersions()
    {
        if (z.Programs.Count == 0 && z.ProgramsError == null) return;
        int h = TextRenderer.MeasureText("Ag", fText).Height + S(2);
        bool idle = z.ProgramUpdateText == null;
        foreach (ProgramRow p in z.Programs)
        {
            int rightX = width - S(16);
            if (p.Newer != null)
            {
                string t = "→ " + p.Newer + " (Update)";
                Size gr = TextRenderer.MeasureText(t, fText);
                var f = new Rectangle(rightX - gr.Width, y, gr.Width, h);
                TextRenderer.DrawText(g!, t, fText, f, ThemeColors.Red, AlignRight);
                using (var pen = new Pen(ThemeColors.Red, 1))
                    g!.DrawLine(pen, f.Left, f.Bottom - S(3), f.Right, f.Bottom - S(3));
                if (idle) programUpdateFields.Add((f, p.Key));
                rightX -= gr.Width + S(10);
            }
            string inst = p.Installed ?? "?";
            Size gi = TextRenderer.MeasureText(inst, fText);
            var versionField = new Rectangle(rightX - gi.Width, y, gi.Width, h);
            TextRenderer.DrawText(g!, inst, fText, versionField,
                                  p.Newer == null && z.ProgramsError == null ? ThemeColors.Green : ThemeColors.Text, AlignRight);
            TextRenderer.DrawText(g!, p.Name, fText, new Rectangle(S(16), y, rightX - S(26), h), ThemeColors.Text, AlignLeft);
            // wie bei den Werkzeugen: der Name öffnet GitHub (Release-Seite), unterstrichen nur unter der Maus
            var nameField = new Rectangle(S(16), y, Math.Min(TextRenderer.MeasureText(p.Name, fText).Width, rightX - S(26)), h);
            if (overRelease == releaseFields.Count)
                using (var pen = new Pen(ThemeColors.Text, 1))
                    g!.DrawLine(pen, nameField.Left, nameField.Bottom - S(3), nameField.Right, nameField.Bottom - S(3));
            releaseFields.Add(nameField);
            y += h;
        }
        if (z.ProgramsError != null) TextLine(z.ProgramsError, null, ThemeColors.Dimmed, fSmall);
        if (z.ProgramUpdateText != null) TextLine(z.ProgramUpdateText, null, ThemeColors.Yellow, fSmall);
        y += S(6);   // Abstand zu den Werkzeugen
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = updateFields.Where(f => f.Field.Contains(e.Location)).Select(f => ((Tool, ToolAction)?)(f.W, f.A)).FirstOrDefault();
        bool onRestart = restartLink.Contains(e.Location);
        int release = hit == null ? releaseFields.FindIndex(f => f.Contains(e.Location)) : -1;
        bool onRelease = release >= 0;
        Cursor = hit != null || onRestart || onRelease || programUpdateFields.Any(f => f.Field.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
        if (release != overRelease)
        {
            bool tipChanged = onRelease != overRelease >= 0;
            overRelease = release;
            Invalidate();   // Unterstrich am Namen ein- bzw. ausblenden
            if (tipChanged) tip.SetToolTip(this, onRelease ? Lang.T("status.openTheLatestRelease") : null);
        }
        if (onRelease) return;
        if (onRestart != overRestart)
        {
            overRestart = onRestart;
            tip.SetToolTip(this, onRestart ? Lang.T("status.restartLlamaSwapNow") : null);
        }
        if (onRestart) return;
        // Gesperrte Knöpfe bekommen keine Mausereignisse – die Bewegung kommt hier an: Tooltip für „ComfyUI“, wenn es nicht installiert ist
        bool onImages = !images.Enabled && images.Bounds.Contains(e.Location);
        if (onImages != overImages)
        {
            overImages = onImages;
            hover = null;
            tip.SetToolTip(this, onImages ? NoComfy : null);
        }
        if (onImages) return;
        if (hit != hover)
        {
            bool repaint = hit?.Item2 == ToolAction.OpenRepo || hover?.A == ToolAction.OpenRepo;
            hover = hit;
            if (repaint) Invalidate();   // Unterstrich am Namen ein- bzw. ausblenden
            tip.SetToolTip(this, hit is (Tool w, ToolAction a)
                ? a switch
                {
                    ToolAction.Uninstall => Updater.ToolName(w) + Lang.T("status.uninstallDots"),
                    ToolAction.DeleteOld => Lang.T("status.deleteOldVersionsOf") + Updater.ToolName(w) + Lang.T("status.text"),
                    ToolAction.Rollback => RollbackTip(w),
                    ToolAction.Update when z.Versions.FirstOrDefault(x => x.Tool == w) is { RestOnly: true, Rest.Details: { Length: > 0 } details } => details,
                    ToolAction.OpenRepo => Lang.T("status.openTheGithubPage") + Updater.ToolName(w) + Lang.T("status.text2"),
                    _ => null,
                }
                : null);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hover?.A == ToolAction.OpenRepo || overRelease >= 0) Invalidate();   // Unterstrich am Namen ausblenden
        hover = null;
        overRelease = -1;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        if (restartLink.Contains(e.Location)) { RestartSwapClicked?.Invoke(); return; }
        foreach (var (field, key) in programUpdateFields)
            if (field.Contains(e.Location)) { ProgramUpdateClicked?.Invoke(key); return; }
        if (releaseFields.Any(f => f.Contains(e.Location)))
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Updater.ReleaseUrl) { UseShellExecute = true }); }
            catch { }
            return;
        }
        foreach (var (fieldControl, w, a) in updateFields)
            if (fieldControl.Contains(e.Location))
            {
                if (a == ToolAction.OpenRepo)
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Updater.RepoUrl(w)) { UseShellExecute = true }); }
                    catch { }
                    return;
                }
                (a switch
                {
                    ToolAction.Uninstall => UninstallClicked, ToolAction.DeleteOld => DeleteOldClicked,
                    ToolAction.Rollback => RollbackClicked, _ => UpdateClicked,
                })?.Invoke(w);
                return;
            }
    }

    /// <summary>Tooltip für „→ … (Downgrade)“: Werkzeug und volle alte Version.</summary>
    private string RollbackTip(Tool w) =>
        Updater.ToolName(w) + Lang.T("status.resetTo") + (z.Versions.FirstOrDefault(x => x.Tool == w)?.Previous ?? Lang.T("manager.theOldVersion")) + Lang.T("status.text3");

    // ------------------------------------------------------------------ Bausteine

    private void Section(string title)
    {
        y += S(12);
        int h = TextRenderer.MeasureText("Ag", fTitle).Height;
        TextRenderer.DrawText(g!, title.ToUpperInvariant(), fTitle, new Rectangle(S(16), y, width - S(32), h), ThemeColors.Accent, AlignLeft);
        y += h;
        using (var p = new Pen(ThemeColors.Border, 1))
            g!.DrawLine(p, S(16), y + S(2), width - S(16), y + S(2));
        y += S(6);
    }

    /// <summary>Zeile mit Name, Zustandspunkt samt Text (wie bei llama-swap) und grauem Zusatz rechts.</summary>
    private void StatusLine(string name, Color color, string status, string? note = null)
    {
        int h = TextRenderer.MeasureText("Ag", fText).Height + S(2);
        // gemeinsame Spalte: die Punkte aller Zeilen stehen untereinander
        int column = new[] { "ComfyUI", "ComfyUI-MCP", Lang.T("status.searxngName") }.Max(t => TextRenderer.MeasureText(t, fText).Width);
        TextRenderer.DrawText(g!, name, fText, new Rectangle(S(16), y, column, h), ThemeColors.Text, AlignLeft);
        int x = S(16) + column + S(10), d = S(9);
        using (var b = new SolidBrush(color))
            g!.FillEllipse(b, x, y + (h - d) / 2, d, d);
        x += d + S(5);
        int statusWidth = TextRenderer.MeasureText(status, fSmall).Width;
        TextRenderer.DrawText(g!, status, fSmall, new Rectangle(x, y, statusWidth, h), color, AlignLeft);
        if (note != null)
        {
            int noteWidth = Math.Min(TextRenderer.MeasureText(note, fSmall).Width, width - S(16) - x - statusWidth - S(10));
            TextRenderer.DrawText(g!, note, fSmall, new Rectangle(width - S(16) - noteWidth, y, noteWidth, h), ThemeColors.Dimmed, AlignRight);
        }
        y += h;
    }

    private void TextLine(string left, string? right, Color color, Font? font = null, Color? rightColor = null)
    {
        Font f = font ?? fText;
        int h = TextRenderer.MeasureText("Ag", f).Height + S(2);
        int rightWidth = 0;
        if (!string.IsNullOrEmpty(right))
        {
            rightWidth = TextRenderer.MeasureText(right, f).Width;
            TextRenderer.DrawText(g!, right, f, new Rectangle(width - S(16) - rightWidth, y, rightWidth, h),
                                  rightColor ?? color, AlignRight);
        }
        int w = width - S(32) - (rightWidth > 0 ? rightWidth + S(10) : 0);
        TextRenderer.DrawText(g!, left, f, new Rectangle(S(16), y, Math.Max(10, w), h), color, AlignLeft);
        y += h;
    }

    private void Bar(string name, double share, string val, Color? color = null)
    {
        share = Math.Clamp(double.IsFinite(share) ? share : 0, 0, 1);
        int h = TextRenderer.MeasureText("Ag", fText).Height + S(4);
        int nameWidth = S(58), valueWidth = S(130);
        TextRenderer.DrawText(g!, name, fText, new Rectangle(S(16), y, nameWidth, h), ThemeColors.Dimmed, AlignLeft);
        TextRenderer.DrawText(g!, val, fText, new Rectangle(width - S(16) - valueWidth, y, valueWidth, h), ThemeColors.Text, AlignRight);

        int x0 = S(16) + nameWidth, x1 = width - S(16) - valueWidth - S(10);
        int bh = S(8), by = y + (h - bh) / 2;
        Color c = color ?? (share >= 0.92 ? ThemeColors.Red : share >= 0.75 ? ThemeColors.Yellow : ThemeColors.Green);   // Ampel, unabhängig vom Akzent
        // Spur und Füllung: rund = Pille, eckig = Rechteck (wie ProgressLine)
        int radius = Appearance.Shape == AppShape.Square ? 0 : bh / 2;
        Skin.FillFrame(g!, new Rectangle(x0, by, x1 - x0, bh), radius, ThemeColors.Background,
            ThemeColors.IsDark ? ThemeColors.Surface : ThemeColors.Border, Color.Empty);
        int fill = (int)Math.Round((x1 - x0) * share);
        if (fill > 0)
            Skin.FillFrame(g!, new Rectangle(x0, by, Math.Max(fill, Math.Min(x1 - x0, 2 * radius)), bh), radius, Color.Transparent, c, Color.Empty);
        y += h;
    }
}
