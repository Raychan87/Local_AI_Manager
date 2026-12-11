using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Art einer Meldung (Sprechblase bzw. Benachrichtigung, Meldungsfenster).</summary>
internal enum HintKind { Info, Warning, Error }

/// <summary>
/// Was der Ablauf vom Tray-Programm braucht: Meldungen, Rückfragen, Einrichtungsdialog, Statusfenster.
/// Windows: TrayApp (WinForms), Linux: App (Avalonia).
/// </summary>
internal interface IManagerHost
{
    /// <summary>Kurze Meldung am Tray-Symbol (Sprechblase bzw. Benachrichtigung).</summary>
    void Hint(string text, HintKind kind);

    /// <summary>Frage mit Ja/Nein. true = Ja.</summary>
    Task<bool> AskAsync(string title, string text);

    /// <summary>Hinweis mit OK/Abbrechen. true = OK.</summary>
    Task<bool> ConfirmAsync(string title, string text);

    /// <summary>Meldungsfenster mit OK.</summary>
    Task MessageAsync(string title, string text, HintKind kind);

    /// <summary>
    /// Rückfrage mit Häkchen (alle zunächst aus) und einem Knopf für die gefährliche Aktion (rot).
    /// Ergebnis: Zustand der Häkchen, null = abgebrochen.
    /// </summary>
    Task<bool[]?> ChooseAsync(string title, string text, IReadOnlyList<(string Label, string? Hint)> options, string okText);

    /// <summary>Neu erzeugten API-Key zeigen (und in die Zwischenablage legen).</summary>
    Task ShowNewKeyAsync(string key);

    /// <summary>Einrichtungsdialog für fehlende Teile (kehrt zurück, wenn er geschlossen ist).</summary>
    Task SetupAsync(IReadOnlyList<Tool> missingList);

    /// <summary>Statusfenster zeigen.</summary>
    void ShowStatus();

    /// <summary>Anzeige jetzt aktualisieren (ruft RefreshAsync auf und zeigt das Ergebnis).</summary>
    Task RefreshDisplayAsync();
}

/// <summary>
/// Ablauf des Tray-Programms, gemeinsam für Windows und Linux: Status alle 1–1,5 s erfassen (AppState), llama-swap
/// starten/stoppen, Modelle laden/entladen, Einrichtung und Updates, Strata-Presets übernehmen, Bild-MCP mitführen,
/// ComfyUI-Fortschritt für den Bild-MCP schreiben, beim Beenden alles stoppen.
/// </summary>
internal sealed class ManagerController : IDisposable
{
    private readonly IManagerHost host;
    private readonly ComfyMonitor comfy = new();
    private readonly TextMonitor textMonitor = new();

    public SwapClient Swap { get; } = new();
    public ImageMcp ImageMcp { get; }
    /// <summary>Suchdienst für den Chat; läuft, solange er installiert ist.</summary>
    public SearXng SearXng { get; }
    public Updater Updater { get; } = new();

    private bool refreshing;
    // Neustart von llama-swap vorgemerkt (neues/geändertes Modell), solange etwas läuft; Grund für die Anzeige
    private string? restartWaitingFor;
    private bool restartPending, autoRestarting;
    private AppState? lastState;
    private DateTime startingUntil = DateTime.MinValue;
    private DateTime nextToken = DateTime.MinValue;
    private TextLast? lastText;
    private bool textRan;
    private readonly Dictionary<string, string> modelNames = new();      // ID -> Anzeigename
    private readonly HashSet<string> strataModels = new();               // deren Werte kommen direkt von Strata
    private readonly DateTime started = DateTime.Now;
    /// <summary>Abstand der automatischen Versionsprüfung (GitHub), solange der Manager läuft.</summary>
    private static readonly TimeSpan VersionCheckInterval = TimeSpan.FromHours(6);
    private DateTime nextModelList = DateTime.MinValue;
    private string? lastProgress;
    private DateTime progressWritten = DateTime.MinValue;

    public ManagerController(IManagerHost host)
    {
        this.host = host;
        ImageMcp = new ImageMcp(Swap.Key);
        SearXng = new SearXng(Swap.Key);
    }

    /// <summary>Statusfenster wurde geöffnet: Modellliste und Token-Werte gleich neu holen.</summary>
    public void WindowOpened()
    {
        nextModelList = DateTime.MinValue;
        nextToken = DateTime.MinValue;
    }

    // ------------------------------------------------------------------ Start

    /// <summary>Eigene ComfyUI-Knoten verknüpfen (auch nach Verschieben/Kopieren des Local_AI-Ordners), Probleme melden.</summary>
    public void CheckCustomNodes()
    {
        SynchronizationContext? ui = SynchronizationContext.Current;
        _ = Task.Run(CustomNodes.Check).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || t.Result.Count == 0) return;
            string text = string.Join("\n", t.Result);
            if (ui != null) ui.Post(_ => host.Hint(text, HintKind.Warning), null);
            else host.Hint(text, HintKind.Warning);
        }, TaskScheduler.Default);
    }

    /// <summary>Beim Start: neuen Key zeigen, fehlende Teile anbieten, neue Strata-Presets übernehmen, llama-swap starten.</summary>
    public async Task StartSequenceAsync(string? newKey)
    {
        ManagerLog.Start($"===== Start Local AI Manager {AppInfo.Version}, Ordner {Paths.Root}, Hardware: {Hardware.Summary()}");
        if (newKey != null) await host.ShowNewKeyAsync(newKey);

        HashSet<string> dontAsk = Setup.DontAsk;
        List<Tool> missingList = Updater.All.Where(w => !Updater.Exists(w) && Updater.Installable(w) && Updater.Available(w)).ToList();
        if (missingList.Any(Updater.Required) || missingList.Any(w => !dontAsk.Contains(w.ToString())))
        {
            ManagerLog.Info("Einrichtungsdialog: fehlt " + string.Join(", ", missingList));
            await host.SetupAsync(missingList);   // installierte Teile prüft der Updater danach selbst neu
            ManagerLog.Info("Einrichtungsdialog geschlossen");
        }

        // llama.cpp für andere Hardware installiert (z. B. CUDA, aber nur AMD-Grafik): Update auf die passende Variante anbieten
        if (Updater.Exists(Tool.LlamaCpp) && Updater.InstalledLlamaVariant() is string have
            && !have.StartsWith(Hardware.WantedBackend switch { LlamaBackend.Cuda => "cuda", LlamaBackend.Vulkan => "vulkan", _ => "cpu" }, StringComparison.Ordinal))
            host.Hint($"llama.cpp ist für {have} installiert, dieser Rechner braucht {Hardware.BackendName(Hardware.WantedBackend)} ({Hardware.Summary()}). "
                      + "Statusfenster → Versionen → llama.cpp → Update.", HintKind.Warning);

        // In Strata (Launcher oder App) neu angelegte Presets gleich als Modell übernehmen
        bool ran = SwapClient.ProcessRunning();
        bool layoutChanged = await FlmModelFolderAsync();
        layoutChanged |= await LlamaLayoutAsync();   // llama-swap braucht danach das neue Makro „modelle“
        List<string> updated = await SyncStrataAsync();
        updated.AddRange(await SyncFlmAsync());
        ManagerLog.Info($"Strata/NPU-Modelle übernommen: {updated.Count}, llama-swap-Prozess läuft: {SwapClient.ProcessRunning()}");
        if ((updated.Count > 0 || layoutChanged) && ran) await RestartSwapAsync();   // flm serve erbt den neuen Modellordner
        else await StartSwapAsync();   // prüft selbst, ob schon eines läuft (und ob es antwortet)
    }

    public async Task<List<string>> SyncStrataAsync()
    {
        try
        {
            List<StrataPreset>? presets = await Strata.ReadAsync();
            List<string> updated = presets == null ? new() : Strata.Apply(presets);
            if (updated.Count > 0)
                host.Hint("Neue Strata-Modelle übernommen: " + string.Join(", ", updated), HintKind.Info);
            // Linux: alte Einträge prüften /v1/models – neuere Strata-Versionen verlangen dort den API-Key
            List<string> repaired = Strata.FixHealthCheck();
            if (repaired.Count > 0)
                host.Hint("Strata-Modelle angepasst (Startprüfung über /health): " + string.Join(", ", repaired), HintKind.Info);
            return updated.Concat(repaired).ToList();
        }
        catch (Exception ex)
        {
            host.Hint("Strata-Presets nicht übernommen: " + ex.Message, HintKind.Warning);
            return new();
        }
    }

    /// <summary>
    /// Geladene FastFlowLM-Modelle (NPU und GPU) als Einträge übernehmen und vorhandene Einträge in die Gruppe ihres Geräts
    /// verschieben (npu bzw. gpu). Gibt die neuen bzw. geänderten IDs zurück.
    /// </summary>
    public async Task<List<string>> SyncFlmAsync()
    {
        if (!Flm.Present()) return new();
        try
        {
            List<string>? installed = await Flm.ReadAsync();
            List<string> added = installed == null ? new() : Flm.Apply(installed);
            if (added.Count > 0) host.Hint("Neue FastFlowLM-Modelle übernommen: " + string.Join(", ", added), HintKind.Info);
            List<string> moved = Flm.AdjustGroups();
            if (moved.Count > 0) host.Hint("FastFlowLM-Modelle der Gruppe ihres Geräts (NPU/GPU) zugeordnet: " + string.Join(", ", moved), HintKind.Info);
            return added.Concat(moved).ToList();
        }
        catch (Exception ex)
        {
            host.Hint("FastFlowLM-Modelle nicht übernommen: " + ex.Message, HintKind.Warning);
            return new();
        }
    }

    /// <summary>
    /// Strata-Launcher öffnen: dort ein Modell einrichten (inkl. Download) und als Preset speichern.
    /// Vorher wird die Grafikkarte frei gemacht, danach werden neue Presets übernommen und llama-swap neu gestartet.
    /// </summary>
    public async Task ManageStrataAsync()
    {
        if (!Setup.StrataPresent())
        {
            if (await host.AskAsync("Local AI Manager", "Strata ist nicht installiert (optional). Jetzt installieren?"))
                await UpdateAsync(Tool.Strata);
            return;
        }
        string window = OperatingSystem.IsWindows() ? "einem Konsolenfenster" : "einem Terminalfenster";
        if (!await host.ConfirmAsync("Local AI Manager – Strata-Modelle",
                $"Der Strata-Launcher öffnet sich in {window}.\n\n" +
                "• Neues Modell: „von vorne einrichten“ wählen, Modell aussuchen (lädt es herunter) und am Ende als Preset speichern.\n" +
                "• Vorhandene Presets lassen sich dort auch ändern oder löschen.\n\n" +
                "Vorher werden alle Modelle entladen (Grafikkarte frei). Nach dem Schließen des Fensters übernimmt der Manager " +
                "neue Presets automatisch als Modell und startet llama-swap neu."))
            return;

        host.Hint("Entlade alle Modelle und öffne den Strata-Launcher …", HintKind.Info);
        if (SwapClient.ProcessRunning()) await Swap.UnloadAsync();
        try { await Strata.LauncherAsync(); }
        catch (Exception ex) { host.Hint(ex.Message, HintKind.Error); return; }
        // Was der Launcher selbst gestartet hat, beenden – sonst belegt es die Grafikkarte neben llama-swap
        await Task.Run(() => Platform.StopStrata(30000));

        List<string> updated = await SyncStrataAsync();
        if (updated.Count == 0) host.Hint("Keine neuen Strata-Presets. Geänderte oder gelöschte Presets gelten nach dem Neustart von llama-swap.", HintKind.Info);
        await RestartSwapAsync();   // auch ohne neue: gelöschte Presets werden ausgeblendet
    }

    /// <summary>ComfyUI vorhanden? Sonst Installation anbieten. true = vorhanden.</summary>
    public async Task<bool> EnsureComfyAsync()
    {
        if (Setup.ComfyPresent()) return true;
        if (await host.AskAsync("Local AI Manager", "ComfyUI ist nicht installiert (optional). Jetzt installieren?"))
            await UpdateAsync(Tool.ComfyUI);
        return false;
    }

    /// <summary>
    /// FastFlowLM-Modelle unter Data\Models\flm wie bei den übrigen Werkzeugen (Entscheidung des Nutzers 08.12.2026):
    /// FLM_MODEL_PATH als Benutzervariable setzen, vorhandene Modelle nach Rückfrage verschieben. Lehnt der Nutzer ab,
    /// bleibt FastFlowLM beim bisherigen Ordner (Einstellung flm_model_folder = keep, keine weitere Frage).
    /// Läuft gerade ein flm, geschieht nichts (nächster Start). true = umgestellt.
    /// </summary>
    private async Task<bool> FlmModelFolderAsync()
    {
        if (!Flm.Present()) return false;
        string wanted = Flm.WantedModelFolder, current = Flm.ModelFolder;
        if (Flm.SamePath(current, wanted))
        {
            // Prozess hat den Ordner schon; Windows: Benutzervariable sicherstellen (z. B. von Hand gelöscht)
            if (OperatingSystem.IsWindows()
                && !Flm.SamePath(Environment.GetEnvironmentVariable("FLM_MODEL_PATH", EnvironmentVariableTarget.User), Flm.WantedBaseFolder))
                Flm.UseWantedModelFolder();
            return RepairFlmModels();
        }
        if (Setup.Setting("flm_model_folder") == "keep") return false;
        if (Flm.Running) { ManagerLog.Info("FastFlowLM läuft – Modellordner wird beim nächsten Start umgestellt"); return false; }

        long size = Flm.FolderSize(current);
        if (size > 0)
        {
            bool move = await host.AskAsync("FastFlowLM-Modelle",
                $"FastFlowLM speichert seine Modelle künftig wie die übrigen Werkzeuge unter\n{wanted}\n\n"
                + $"Im bisherigen Ordner liegen {size / 1e9:0.#} GB Modelle:\n{current}\n\nJetzt dorthin verschieben?\n\n"
                + "Nein: FastFlowLM bleibt beim bisherigen Ordner (keine weitere Frage).");
            if (!move)
            {
                Setup.SetSetting("flm_model_folder", "keep");
                ManagerLog.Info("FastFlowLM-Modellordner: Nutzer behält " + current);
                return false;
            }
            host.Hint($"FastFlowLM-Modelle werden verschoben ({size / 1e9:0.#} GB) …", HintKind.Info);
            try
            {
                int skipped = await Flm.MoveModelsAsync(current, wanted, new Progress<string>(ManagerLog.Info));
                if (skipped > 0)
                    host.Hint($"{skipped} Einträge gab es im neuen Ordner schon – sie liegen weiter in {current}.", HintKind.Warning);
            }
            catch (Exception ex)
            {
                ManagerLog.Write("FastFlowLM-Modelle nicht (ganz) verschoben: " + ex);
                bool partly = Directory.Exists(wanted) && Directory.EnumerateFileSystemEntries(wanted).Any();
                host.Hint("FastFlowLM-Modelle nicht (ganz) verschoben: " + ex.Message
                          + (partly ? $" – der Rest liegt noch in {current}." : " – FastFlowLM bleibt beim bisherigen Ordner."), HintKind.Error);
                if (!partly) return false;   // nichts verschoben: alter Ordner bleibt gültig
            }
        }
        Flm.UseWantedModelFolder();
        RepairFlmModels();
        ManagerLog.Info($"FLM_MODEL_PATH = {Flm.WantedBaseFolder}, Modelle in {wanted} (vorher {current})");
        host.Hint("FastFlowLM speichert seine Modelle jetzt unter " + wanted, HintKind.Info);
        return true;
    }

    /// <summary>
    /// Modelle, die frühere Versionen direkt nach Data\Models\flm\&lt;Modell&gt;\ verschoben haben, nach Data\Models\flm\models\
    /// nachziehen (dort sucht FastFlowLM). Nicht, solange flm läuft. true = etwas verschoben.
    /// </summary>
    private bool RepairFlmModels()
    {
        if (Flm.Running) return false;
        try
        {
            int moved = Flm.MoveMisplacedModels();
            if (moved == 0) return false;
            ManagerLog.Info($"FastFlowLM: {moved} Modelle nach {Flm.WantedModelFolder} verschoben");
            host.Hint($"{moved} FastFlowLM-Modelle in den richtigen Ordner verschoben ({Flm.WantedModelFolder}).", HintKind.Info);
            return true;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("FastFlowLM-Modelle nicht nach models verschoben: " + ex);
            host.Hint("FastFlowLM-Modelle nicht in den Ordner models verschoben: " + ex.Message, HintKind.Error);
            return false;
        }
    }

    /// <summary>
    /// llama.cpp-Modelle in die neue Ablage Data\Models\llama.cpp\&lt;Modell&gt;\ umziehen (einmalig, ohne Rückfrage:
    /// nur Umbenennen auf demselben Laufwerk). true = umgestellt.
    /// </summary>
    private async Task<bool> LlamaLayoutAsync()
    {
        string? skip = LlamaLayout.Skip();
        if (skip != null)
        {
            if (skip != "schon umgestellt") ManagerLog.Info("llama.cpp-Ablage nicht umgestellt: " + skip);
            return false;
        }
        try
        {
            int moved = await Task.Run(() => LlamaLayout.Run(ManagerLog.Info));
            ManagerLog.Info($"llama.cpp-Ablage umgestellt: {moved} Einträge nach {LlamaModels.MacroValue}");
            if (moved > 0) host.Hint($"llama.cpp-Modelle liegen jetzt je Modell in einem Ordner unter Data\\Models\\llama.cpp ({moved} verschoben).", HintKind.Info);
            return true;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("llama.cpp-Ablage nicht umgestellt: " + ex);
            host.Hint("llama.cpp-Modelle nicht umsortiert: " + ex.Message + " – alles bleibt wie bisher.", HintKind.Warning);
            return false;
        }
    }

    /// <summary>
    /// Nach neuen oder geänderten Modellen: llama-swap gleich neu starten, wenn nichts läuft; sonst vormerken und
    /// nachholen, sobald frei (ein Neustart beendet ComfyUI samt Bild und entlädt die Modelle). true = jetzt neu gestartet.
    /// </summary>
    public async Task<bool> RestartSwapWhenFreeAsync()
    {
        if (SwapClient.ProcessRunning() && BusyReason(lastState) is string why)
        {
            restartPending = true;
            restartWaitingFor = why;
            ManagerLog.Info("Neustart von llama-swap vorgemerkt, wartet auf: " + why);
            await host.RefreshDisplayAsync();
            return false;
        }
        await RestartSwapAsync();
        return true;
    }

    /// <summary>Für das Modelle-Fenster: waitUntilFree = erst, wenn nichts läuft (sonst vormerken), false = sofort
    /// (z. B. vor dem Löschen von Dateien, die das geladene Modell sperrt). true = jetzt neu gestartet.</summary>
    public async Task<bool> RestartSwapAsync(bool waitUntilFree)
    {
        if (waitUntilFree) return await RestartSwapWhenFreeAsync();
        await RestartSwapAsync();
        return true;
    }

    /// <summary>„jetzt neu starten“ im Statusfenster: vorgemerkten Neustart sofort ausführen; läuft noch etwas, erst fragen.</summary>
    public async Task RestartSwapNowAsync()
    {
        if (BusyReason(lastState) is string why
            && !await host.AskAsync("Local AI Manager", $"Gerade: {why}.\n\nDer Neustart von llama-swap entlädt alle Modelle und bricht ein laufendes Bild " +
                                                        "bzw. eine laufende Anfrage ab.\n\nTrotzdem jetzt neu starten?"))
            return;
        ManagerLog.Info("Neustart von llama-swap von Hand (vorgemerkt war: " + (restartWaitingFor ?? "–") + ")");
        await RestartSwapAsync();
        host.Hint("llama-swap neu gestartet – neue bzw. geänderte Modelle sind jetzt verfügbar.", HintKind.Info);
    }

    /// <summary>Vorgemerkten Neustart nachholen, sobald nichts mehr läuft (aus RefreshAsync).</summary>
    private async Task AutoRestartAsync()
    {
        autoRestarting = true;
        try
        {
            await Task.Yield();   // erst nach dem Ende der laufenden Abfrage
            ManagerLog.Info("vorgemerkter Neustart von llama-swap: jetzt frei");
            await RestartSwapAsync();
            host.Hint("llama-swap neu gestartet – neue bzw. geänderte Modelle sind jetzt verfügbar.", HintKind.Info);
        }
        catch (Exception ex) { ManagerLog.Write("vorgemerkter Neustart von llama-swap: " + ex.Message); }
        finally { autoRestarting = false; }
    }

    /// <summary>Warum llama-swap gerade nicht neu starten soll (null = frei). Modelle in Gruppen mit persistent
    /// (cpu, npu) zählen nicht: sie bleiben geladen, bis llama-swap endet – sonst käme der Neustart nie.</summary>
    private static string? BusyReason(AppState? z)
    {
        if (z == null) return null;
        if (z.Mcp is { Running: true } || z.Comfy is { Computing: true } || z.Comfy is { Queued: > 0 }) return "Bild in Arbeit";
        if (z.TextLive != null) return "Anfrage läuft";
        if (ModelTest.Current != null) return "„Testen“ läuft";
        if (z.Models.Any(m => m.Switching)) return "Modell wird geladen";
        RunningModel? loaded = z.Models.FirstOrDefault(m => m.Id == "comfyui_auto" || !Persistent(m.Id));
        return loaded == null ? null : (loaded.Id == "comfyui_auto" ? "ComfyUI" : loaded.DisplayName) + " geladen";

        static bool Persistent(string id)
        {
            try { return ConfigFile.GroupOf(id) is "cpu" or "npu"; }
            catch (IOException) { return false; }
        }
    }

    /// <summary>llama-swap mit frisch erzeugter Konfiguration neu starten (Bild-MCP folgt von selbst).</summary>
    public async Task RestartSwapAsync()
    {
        restartPending = false;
        restartWaitingFor = null;
        if (SwapClient.ProcessRunning())
        {
            await Swap.UnloadAsync();
            await Task.Delay(1500);
            SwapClient.Exit();
            for (int i = 0; i < 20 && SwapClient.ProcessRunning(); i++) await Task.Delay(250);   // wirklich beendet?
        }
        await StartSwapAsync();
        await host.RefreshDisplayAsync();
    }

    // ------------------------------------------------------------------ Status

    /// <summary>
    /// Alle Anzeigen neu erfassen. windowVisible: Statusfenster ist offen (dann auch GPU, Token-Werte, Modellliste).
    /// null = eine Abfrage läuft schon.
    /// </summary>
    public async Task<AppState?> RefreshAsync(bool windowVisible)
    {
        if (refreshing) return null;
        refreshing = true;
        try
        {
            var z = new AppState { KeyMissing = Swap.Key.Length == 0 };
            z.SwapRunning = await Swap.RunningAsync();
            z.SwapStarting = !z.SwapRunning && DateTime.Now < startingUntil;
            if (z.SwapRunning)
            {
                startingUntil = DateTime.MinValue;
                z.Models = await Swap.CurrentAsync() ?? new List<RunningModel>();
                foreach (RunningModel m in z.Models)
                {
                    modelNames[m.Id] = m.DisplayName;
                    if ((m.Cmd ?? "").Contains("strata", StringComparison.OrdinalIgnoreCase)) strataModels.Add(m.Id);
                }
            }
            // „Testen“ im Modellfenster: der Testserver läuft außerhalb von llama-swap, soll aber wie ein Modell zu sehen sein
            if (ModelTest.Current is RunningModel test) z.Models.Add(test);
            if (ModelTest.LastRequest is TextLast tested && (lastText == null || tested.End > lastText.End)) lastText = tested;
            if (z.Models.Count > 0)
            {
                // Textmodelle live: was läuft gerade, Token/s, letzte Anfrage
                (TextLive? live, TextLast? latest) = await textMonitor.QueryAsync(z.Models);
                z.TextLive = live;
                if (latest != null && (lastText == null || latest.End > lastText.End)) lastText = latest;
                if (textRan && live == null) nextToken = DateTime.MinValue;   // gerade fertig: Werte gleich holen
                textRan = live != null;
            }

            RunningModel? cm = z.ComfyModel;
            z.ComfyLoaded = cm != null;
            comfy.Connect(cm is { Ready: true } ? ComfyUrl(cm) : null);
            if (cm is { Ready: true }) z.Comfy = await comfy.StateAsync();
            z.Mcp = McpStatus.Read();
            WriteComfyProgress(z);

            // Bild-MCP läuft zusammen mit llama-swap (Prozess, nicht /health: kurze Hänger sollen ihn nicht beenden).
            // Während eines ComfyUI-Updates pausiert er, weil pip sonst seine geladenen Pakete nicht ersetzen kann.
            // Ohne ComfyUI (optional) gibt es kein Python dafür und keine Bilder: dann bleibt er aus.
            // Linux: Den Bild-MCP gibt es dort noch nicht (eigener späterer Schritt) – ohne ComfyUI-MCP-Ordner bleibt er aus.
            z.ComfyMissing = !Setup.ComfyPresent();
            z.McpMissing = !OperatingSystem.IsWindows() && !Directory.Exists(Paths.Mcp);
            await ImageMcp.SyncAsync(SwapClient.ProcessRunning() && !z.ComfyMissing && !z.McpMissing && Updater.Running != Tool.ComfyUI);
            z.McpServiceRunning = ImageMcp.Running;
            z.McpServiceReady = ImageMcp.Ready;
            z.McpServiceError = ImageMcp.Error;
            // SearXNG läuft mit dem Manager, sobald installiert; während Update/Zurückspielen/Entfernen pausiert er
            await SearXng.SyncAsync(Updater.Exists(Tool.SearXng) && Updater.Running != Tool.SearXng);
            z.SearchRunning = SearXng.Running;
            z.SearchReady = SearXng.Ready;
            z.SearchError = SearXng.Error;
            z.Hidden = SwapClient.Hidden;

            (z.RamUsedGb, z.RamTotalGb) = SystemInfo.Ram();
            z.CpuPercent = SystemInfo.Cpu();
            if (windowVisible)
            {
                z.Gpu = await SystemInfo.GpuAsync();
                z.GpuMissing = SystemInfo.NvidiaMissing;
                z.Sensors = Sensors.Read();
                if (z.SwapRunning && DateTime.Now >= nextToken)
                {
                    // llama.cpp-Modelle: Werte der letzten Anfrage aus llama-swap (Strata liefert sie dort nicht)
                    if (await Swap.LastTokensAsync() is TokenInfo t && !strataModels.Contains(t.Model)
                        && (t.Output > 0 || t.TokensPerSec >= 0) && t.ToTime is DateTime time)
                    {
                        var updated = new TextLast(modelNames.GetValueOrDefault(t.Model, t.Model), t.Input, t.Input, 0,
                            t.PromptPerSec >= 0 ? t.PromptPerSec : (double?)null, null, t.Output,
                            t.TokensPerSec >= 0 ? t.TokensPerSec : (double?)null, null, time);
                        if (lastText == null || updated.End > lastText.End.AddSeconds(2)) lastText = updated;
                    }
                    nextToken = DateTime.Now.AddSeconds(5);
                }
                z.TokenUnavailable = !Swap.TokenAvailable;
                if (z.SwapRunning && DateTime.Now >= nextModelList)
                {
                    z.ModelList = await Swap.ModelsAsync();
                    if (z.ModelList != null) nextModelList = DateTime.Now.AddSeconds(30);
                }
            }

            // Versionen: 20 s nach dem Programmstart, danach alle VersionCheckInterval (läuft der Manager tagelang, kämen
            // neue Versionen sonst nie an); außerdem von Hand über das Menü und nach einem Update
            z.Versions = Updater.Lines;
            z.Programs = Updater.ProgramLines;
            z.ProgramsError = Updater.ProgramError;
            z.VersionsChecked = Updater.CheckedAt;
            z.UpdateRunning = Updater.Running;
            z.UpdateText = Updater.ProgressInfo;
            bool due = Updater.CheckedAt == DateTime.MinValue
                ? DateTime.Now - started > TimeSpan.FromSeconds(20)
                : DateTime.Now - Updater.CheckedAt > VersionCheckInterval;
            if (due && Updater.Running == null) _ = Updater.CheckAsync();

            z.TextLast = lastText;
            z.Led = z.DetermineLed();
            if (restartPending)
            {
                string? why = BusyReason(z);
                if (!SwapClient.ProcessRunning()) restartPending = false;   // llama-swap aus: liest die Konfiguration beim nächsten Start
                else if (why != null) restartWaitingFor = why;
                else if (!autoRestarting && Updater.Running == null) _ = AutoRestartAsync();
                z.SwapRestartPending = restartPending;
                z.SwapRestartWaitingFor = restartWaitingFor;
            }
            lastState = z;
            return z;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
        finally
        {
            refreshing = false;
        }
    }

    /// <summary>
    /// ComfyUI-Fortschritt für den Bild-MCP (der ihn an den Chat weitergibt – auch übers Netz, wo ComfyUI selbst
    /// nicht erreichbar ist): ComfyUI-MCP/comfy_progress.json, bei Änderung sofort, sonst alle 4 s.
    /// </summary>
    private void WriteComfyProgress(AppState z)
    {
        try
        {
            if (!Directory.Exists(Paths.Mcp)) return;
            RunningModel? cm = z.ComfyModel;
            ComfyState? c = z.Comfy;
            var o = new JsonObject
            {
                ["comfy"] = cm == null ? "off" : cm.Ready ? "ready" : "loading",
                ["computing"] = c?.Computing ?? false, ["step"] = c?.Step, ["max"] = c?.Max,
                ["pass"] = c?.Pass ?? 0, ["queued"] = c?.Queued ?? 0,
                // Plan des Bild-MCP (comfy_job.json): Teil x/N, Kachel, Anteil am ganzen Auftrag
                ["job"] = c?.Job, ["part"] = c?.Part ?? 0, ["parts"] = c?.Parts ?? 0,
                ["done"] = Math.Round(c?.Done ?? 0, 3), ["tile"] = c?.Tile ?? 0, ["tiles"] = c?.Tiles ?? 0,
            };
            string content = o.ToJsonString();
            if (content == lastProgress && DateTime.Now - progressWritten < TimeSpan.FromSeconds(4)) return;
            o["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            string file = Path.Combine(Paths.Mcp, "comfy_progress.json");
            File.WriteAllText(file + ".tmp", o.ToJsonString());
            File.Move(file + ".tmp", file, true);
            lastProgress = content;
            progressWritten = DateTime.Now;
        }
        catch { }   // Datei kurz gesperrt: beim nächsten Takt
    }

    /// <summary>Eigener Port von ComfyUI (aus /running), damit die Abfragen nicht über llama-swap laufen.</summary>
    private static string? ComfyUrl(RunningModel m)
    {
        if (!string.IsNullOrEmpty(m.Proxy) && m.Proxy.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !m.Proxy.Contains("${"))
            return m.Proxy.TrimEnd('/');
        if (m.Cmd != null)
        {
            var t = Regex.Match(m.Cmd, @"--port\s+(\d+)");
            if (t.Success) return "http://127.0.0.1:" + t.Groups[1].Value;
        }
        return null;
    }

    // ------------------------------------------------------------------ Befehle

    public async Task StartSwapAsync()
    {
        if (SwapClient.ProcessRunning())
        {
            // Läuft ein llama-swap, das nicht antwortet (hängt, von Hand ohne Konfiguration gestartet, Rest eines Absturzes),
            // würde sonst nie ein neues gestartet – die Anzeige bliebe auf „aus“, ohne Log. Dann beenden und neu starten.
            if (DateTime.Now < startingUntil || await SwapRespondsAsync()) { ManagerLog.Info("llama-swap läuft schon – kein neuer Start"); return; }
            ManagerLog.Write("llama-swap-Prozess läuft, antwortet aber nicht auf Port " + SwapClient.Port + " – wird beendet und neu gestartet");
            host.Hint("llama-swap lief, antwortete aber nicht – wird neu gestartet …", HintKind.Warning);
            SwapClient.Exit();
            for (int i = 0; i < 20 && SwapClient.ProcessRunning(); i++) await Task.Delay(250);
            if (SwapClient.ProcessRunning())
            {
                ManagerLog.Write("hängender llama-swap-Prozess ließ sich nicht beenden");
                host.Hint("Ein hängendes llama-swap lässt sich nicht beenden (läuft es unter einem anderen Benutzer?). Bitte im Task-Manager beenden.", HintKind.Error);
                return;
            }
        }
        try
        {
            startingUntil = DateTime.Now.AddSeconds(60);
            // Läuft llama-swap nicht, gehört ein noch laufendes Strata zu keinem llama-swap mehr (z. B. nach
            // build.bat oder Absturz: Strata löst sich beim Start vom Job). Es belegt unsichtbar die Grafikkarte
            // und würde beim nächsten Laden per --restart ersetzt -> vorher sauber beenden.
            if (Setup.StrataPresent()) await Task.Run(() => Platform.StopStrata(30000));
            if (SwapClient.ProcessRunning()) { ManagerLog.Info("llama-swap wurde inzwischen gestartet – kein neuer Start"); return; }
            if (!LocalPorts.IsFree(SwapClient.Port))
            {
                startingUntil = DateTime.MinValue;
                ManagerLog.Write($"Port {SwapClient.Port} ist belegt – llama-swap wird nicht gestartet");
                host.Hint($"Port {SwapClient.Port} ist belegt (anderes Programm) – llama-swap startet nicht. "
                          + "In den Einstellungen des Managers einen anderen Port wählen.", HintKind.Error);
                return;
            }
            ManagerLog.Info($"starte llama-swap: {SwapClient.Exe} (vorhanden: {File.Exists(SwapClient.Exe)}), config.yaml vorhanden: {File.Exists(Paths.SwapConfig)}");
            if (!SwapClient.Launch())
            {
                ManagerLog.Write("Start nicht möglich: Programm oder config.yaml fehlt");
                host.Hint(File.Exists(Paths.SwapConfig) ? Path.GetFileName(SwapClient.Exe) + " nicht gefunden in " + Paths.SwapFolder
                                                        : "config.yaml fehlt: " + Paths.SwapConfig, HintKind.Error);
                return;
            }
            startingUntil = DateTime.Now.AddSeconds(30);
            // Endet llama-swap gleich wieder (z. B. Fehler in config.yaml, Port belegt, vom Virenscanner blockiert),
            // das sichtbar machen statt nur "startet …"
            await Task.Delay(3000);
            if (SwapClient.ProcessRunning()) ManagerLog.Info("llama-swap läuft nach 3 s");
            else ManagerLog.Write($"llama-swap nach 3 s beendet, Code {SwapClient.ExitCode}, letzte Zeile: {SwapClient.LastLine}");
            if (SwapClient.ExitCode is int code && !SwapClient.ProcessRunning())
            {
                startingUntil = DateTime.MinValue;
                host.Hint($"llama-swap ist gleich wieder beendet (Code {code})" + (SwapClient.LastLine is string z ? ": " + z : "")
                          + " – Log: " + Paths.Log("llama-swap.log"), HintKind.Error);
            }
        }
        catch (Exception ex)
        {
            ManagerLog.Write("llama-swap startet nicht: " + ex);
            host.Hint("llama-swap startet nicht: " + ex.Message + " (" + SwapClient.Exe + ")", HintKind.Error);
        }
    }

    /// <summary>Antwortet llama-swap? Bis zu drei Versuche im Abstand von einer Sekunde (gerade erst gestartet).</summary>
    private async Task<bool> SwapRespondsAsync()
    {
        for (int i = 0; i < 3; i++)
        {
            if (await Swap.RunningAsync()) return true;
            await Task.Delay(1000);
        }
        return false;
    }

    public async Task UnloadAllAsync()
    {
        host.Hint("Entlade alle Modelle …", HintKind.Info);
        await Swap.UnloadAsync();
        host.Hint("Grafikkarte ist frei.", HintKind.Info);
        await host.RefreshDisplayAsync();
    }

    public async Task LoadModelAsync(string id)
    {
        host.Hint($"Lade {id} … (andere Modelle auf der GPU werden dafür beendet)", HintKind.Info);
        _ = host.RefreshDisplayAsync();
        string? error = await Swap.LoadAsync(id);
        host.Hint(error == null ? $"{id} ist geladen." : $"{id} konnte nicht geladen werden: {error}",
                  error == null ? HintKind.Info : HintKind.Error);
        await host.RefreshDisplayAsync();
    }

    public async Task UnloadModelAsync(string id)
    {
        string? error = await Swap.UnloadAsync(id);
        if (error != null) host.Hint($"{id} nicht entladen: {error}", HintKind.Error);
        await host.RefreshDisplayAsync();
    }

    public async Task CheckUpdatesAsync()
    {
        await Updater.CheckAsync();
        host.ShowStatus();
    }

    /// <summary>Werkzeug aktualisieren bzw. installieren – nach Rückfrage, Fortschritt im Statusfenster.</summary>
    public async Task UpdateAsync(Tool w)
    {
        VersionRow? v = Updater.Lines.FirstOrDefault(x => x.Tool == w);
        string name = Updater.GetName(w);
        bool updated = !Updater.Exists(w);
        if (!Updater.Installable(w))
        {
            await host.MessageAsync("Local AI Manager", Updater.Description(w), HintKind.Info);
            return;
        }
        string swapExe = Path.GetFileName(SwapClient.Exe);
        string text = updated
            ? $"{name} {v?.IsNew ?? ""} installieren?\n\n{Updater.Description(w)}"
              + (w is Tool.ComfyUI or Tool.Strata or Tool.ExLlama or Tool.Flm ? "\n\nllama-swap wird danach neu gestartet." : "")
            : $"{name} von {v?.Installed ?? "?"} auf {v?.IsNew ?? "die neueste Version"} aktualisieren?\n\n"
              + (w == Tool.ComfyUI ? "ComfyUI wird dafür entladen."
                 : w == Tool.Strata ? "Strata wird dafür beendet."
                 : w == Tool.ExLlama ? "Alle Modelle werden dafür entladen. Der alte Stand bleibt als TabbyAPI_alt erhalten."
                 : w == Tool.Ffmpeg ? "Die alte Version bleibt als ffmpeg_alt erhalten."
                 : w == Tool.Flm ? "Die NPU-Modelle werden dafür entladen. Das Installationsprogramm fragt nach Administratorrechten."
                 : w == Tool.SearXng ? "Die Websuche ist dafür kurz aus. Der alte Stand bleibt als SearXNG_alt erhalten."
                 : w == Tool.LlamaCpp && v?.IsNew is string n && Regex.IsMatch(n, @"\s(CUDA|Vulkan|CPU)") ?
                     $"Installiert wird die Variante für diesen Rechner ({Hardware.Summary()}).\nAlle Modelle werden entladen und llama-swap kurz beendet."
                 : "Alle Modelle werden entladen und llama-swap kurz beendet.")
              + (w == Tool.LlamaCpp ? "\nDie alte Version bleibt als llama.cpp_alt erhalten." : "")
              + (w == Tool.LlamaSwap ? $"\nDie alte Version bleibt als {swapExe}.alt erhalten." : "");
        if (!await host.AskAsync(updated ? "Local AI Manager – Installation" : "Local AI Manager – Update", text))
            return;
        if (updated && !Updater.Required(w))   // ab jetzt gewollt: wieder im Startdialog anbieten
        {
            HashSet<string> list = Setup.DontAsk;
            if (list.Remove(w.ToString())) Setup.DontAsk = list;
        }
        host.Hint($"{name} wird {(updated ? "installiert" : "aktualisiert")} … (Fortschritt im Statusfenster)", HintKind.Info);
        host.ShowStatus();
        if (w == Tool.SearXng) SearXng.Stop();   // Dateien freigeben; startet danach von selbst wieder
        string? error = await Updater.RefreshAsync(w, Swap);
        if (w is Tool.LlamaSwap or Tool.LlamaCpp || (updated && w is Tool.ComfyUI or Tool.Strata or Tool.ExLlama or Tool.Flm))
            startingUntil = DateTime.Now.AddSeconds(30);
        if (error == null)
            host.Hint($"{name} ist {(updated ? "installiert" : "aktualisiert")}."
                      + (updated && w == Tool.Strata ? " Modell einrichten: docs/install-windows.de.md, Schritt 4." : "")
                      + (updated && w == Tool.ExLlama && OperatingSystem.IsWindows() ? " Modelle: Rechtsklick → Modelle … → Reiter exllamav3." : "")
                      + (updated && w == Tool.Flm ? " Modelle laden: Menü → „NPU-Modelle …“." : "")
                      + (updated && w == Tool.SearXng ? $" Der Chat sucht ab jetzt darüber; für das Notebook Port {SearXng.Port} in der Firewall freigeben." : ""), HintKind.Info);
        else
            await host.MessageAsync("Local AI Manager", $"{name}: {(updated ? "Die Installation" : "Das Update")} hat nicht geklappt.\n\n{error}",
                                    HintKind.Error);
        await Updater.CheckAsync();
        await host.RefreshDisplayAsync();
    }

    /// <summary>Werkzeug deinstallieren – Dialog mit Häkchen für Modelle und config.yaml-Einträge.</summary>
    public async Task UninstallAsync(Tool w)
    {
        if (!Updater.Uninstallable(w) || Updater.Running != null) return;
        string name = Updater.GetName(w);
        host.Hint($"{name}: Größe wird ermittelt …", HintKind.Info);
        UninstallPlan plan = await Task.Run(() => Updater.Plan(w));
        List<string> old = Updater.OldVersions(w);
        long oldBytes = await Task.Run(() => Updater.Size(old));

        var text = new System.Text.StringBuilder($"{name} wirklich deinstallieren?\n\nGelöscht wird:\n");
        if (plan.Program.Count == 0 && old.Count == 0) text.Append("  (keine Programmdateien gefunden)\n");
        else if (w == Tool.ComfyUI)
            text.Append($"  {Updater.Rel(Paths.ComfyUI)} – Programm und Python ({Updater.SizeText(plan.ProgramBytes)})\n");
        else
            foreach (string p in plan.Program) text.Append($"  {Updater.Rel(p)}\n");
        if (w != Tool.ComfyUI && plan.ProgramBytes > 0) text.Append($"  zusammen {Updater.SizeText(plan.ProgramBytes)}\n");
        foreach (string p in old) text.Append($"  {Updater.Rel(p)} (alte Version)\n");
        if (old.Count > 0) text.Append($"  alte Versionen zusammen {Updater.SizeText(oldBytes)}\n");
        if (w == Tool.Strata && OperatingSystem.IsWindows()) text.Append("  der Strata-Eintrag im Benutzer-PATH\n");
        if (w == Tool.Flm) text.Append(OperatingSystem.IsWindows() ? "  über das Deinstallationsprogramm von Windows (Administratorrechte)\n"
                                                                   : "  das Paket per apt (sudo); NPU-Treiber und XRT bleiben\n");
        if (plan.Kept.Count > 0)
            text.Append("\nBleibt erhalten:\n  " + string.Join(", ", plan.Kept.Select(Path.GetFileName)) + " (in " + Updater.Rel(Path.Combine(Paths.ComfyUI, "ComfyUI")) + ")\n"
                        + "  Eine spätere Neuinstallation übernimmt diese Ordner.\n");
        text.Append("\nDas lässt sich nicht rückgängig machen.");

        var options = new List<(string Label, string? Hint)>();
        int modelIndex = -1, entryIndex = -1;
        if (plan.Models.Count > 0)
        {
            modelIndex = options.Count;
            options.Add(("Auch die Modelle löschen", $"{plan.ModelLabel}, {Updater.SizeText(plan.ModelBytes)}"
                         + (w == Tool.ComfyUI ? ". Ohne Häkchen bleiben sie für eine Neuinstallation liegen." : "")));
        }
        if (plan.Entries.Count > 0)
        {
            entryIndex = options.Count;
            options.Add(($"Auch die {plan.Entries.Count} Einträge aus config.yaml entfernen",
                         string.Join(", ", plan.Entries.Take(6)) + (plan.Entries.Count > 6 ? ", …" : "")
                         + ". Ohne Häkchen werden sie nur ausgeblendet, solange das Werkzeug fehlt; entfernte Einträge"
                         + " kommen bei einer Neuinstallation nicht von selbst zurück."));
        }

        bool[]? choice = await host.ChooseAsync("Local AI Manager – Deinstallieren", text.ToString(), options, "Deinstallieren");
        if (choice == null) return;
        bool models = modelIndex >= 0 && choice[modelIndex];
        bool entries = entryIndex >= 0 && choice[entryIndex];

        host.Hint($"{name} wird deinstalliert … (Fortschritt im Statusfenster)", HintKind.Info);
        host.ShowStatus();
        if (w == Tool.ComfyUI) ImageMcp.Stop();   // der Bild-MCP läuft mit dem Python von ComfyUI
        if (w == Tool.SearXng) SearXng.Stop();
        string? error = await Updater.UninstallAsync(plan, models, entries, Swap);
        startingUntil = DateTime.Now.AddSeconds(30);
        if (error == null) host.Hint($"{name} ist deinstalliert.", HintKind.Info);
        else await host.MessageAsync("Local AI Manager", $"{name}: Nicht alles ließ sich löschen.\n\n{error}\n\n"
                                     + "Läuft noch ein Programm, das die Dateien benutzt? Dann beenden und noch einmal deinstallieren.", HintKind.Error);
        await Updater.CheckAsync();
        await host.RefreshDisplayAsync();
    }

    /// <summary>Alte Versionen (…_alt) eines Werkzeugs löschen – nach Rückfrage mit Ordnern und Größe.</summary>
    public async Task DeleteOldAsync(Tool w)
    {
        List<string> old = Updater.OldVersions(w);
        if (old.Count == 0) return;
        long bytes = await Task.Run(() => Updater.Size(old));
        string name = Updater.GetName(w);
        string list = string.Join("\n", old.Select(p => "  " + Updater.Rel(p)));
        if (!await host.AskAsync("Local AI Manager – Alte Versionen löschen",
                $"Alte Versionen von {name} löschen?\n\n{list}\n\nzusammen {Updater.SizeText(bytes)} – das lässt sich nicht rückgängig machen."))
            return;
        string? error = await Updater.DeleteOldAsync(w);
        if (error == null) host.Hint($"Alte Versionen von {name} gelöscht ({Updater.SizeText(bytes)}).", HintKind.Info);
        else await host.MessageAsync("Local AI Manager", $"{name}: Nicht alles ließ sich löschen.\n\n{error}", HintKind.Error);
        await host.RefreshDisplayAsync();
    }

    /// <summary>Alte Version (…_alt) zurückspielen – nach Rückfrage mit Versionen und Größe; die aktuelle Version wird gelöscht.</summary>
    public async Task RollbackAsync(Tool w)
    {
        if (Updater.Running != null || Updater.RollbackSource(w) == null) return;
        VersionRow? v = Updater.Lines.FirstOrDefault(x => x.Tool == w);
        string name = Updater.GetName(w);
        string to = v?.Previous ?? "die alte Version";
        List<string> current = await Task.Run(() => Updater.RollbackRemoves(w));
        long bytes = await Task.Run(() => Updater.Size(current));
        string terminal = OperatingSystem.IsWindows() ? "Konsolenfenster" : "Terminalfenster";

        var text = new System.Text.StringBuilder($"{name} von {v?.Installed ?? "?"} auf {to} zurücksetzen?\n\n");
        if (current.Count > 0)
        {
            text.Append("Die aktuelle Version wird gelöscht:\n");
            if (w is Tool.ComfyUI) text.Append($"  {Updater.Rel(Paths.ComfyUI)} – Programm und Python\n");
            else if (w is Tool.ExLlama) text.Append($"  {Updater.Rel(Paths.TabbyApi)} – Quelltext (ohne venv)\n");
            else if (w is Tool.SearXng) text.Append($"  {Updater.Rel(SearXng.Folder)} – Quelltext (ohne venv und settings.yml)\n");
            else foreach (string p in current) text.Append($"  {Updater.Rel(p)}\n");
            text.Append($"  zusammen {Updater.SizeText(bytes)}\n\n");
        }
        text.Append(w switch
        {
            Tool.LlamaSwap or Tool.LlamaCpp => "Alle Modelle werden entladen und llama-swap kurz beendet.\n\n",
            Tool.ExLlama => $"Alle Modelle werden entladen. Die Python-Umgebung (venv) und config.yml bleiben; uv passt die Pakete im {terminal} an den alten Stand an (einige Minuten).\n\n",
            Tool.ComfyUI => "ComfyUI wird entladen. Modelle, eigene Knoten, Ausgabe und Einstellungen (models, custom_nodes, output, user) bleiben unverändert.\n\n",
            Tool.SearXng => $"Die Websuche ist dafür kurz aus. Python-Umgebung (venv) und settings.yml bleiben; uv passt die Pakete im {terminal} an.\n\n",
            _ => "",
        });
        text.Append("Das lässt sich nicht rückgängig machen – zur neuen Version geht es danach nur mit einem neuen Update.");
        if (!await host.AskAsync("Local AI Manager – Alte Version zurückspielen", text.ToString()))
            return;

        host.Hint($"{name} wird auf {to} zurückgesetzt … (Fortschritt im Statusfenster)", HintKind.Info);
        host.ShowStatus();
        if (w == Tool.ComfyUI) ImageMcp.Stop();   // der Bild-MCP läuft mit dem Python von ComfyUI; startet danach von selbst wieder
        if (w == Tool.SearXng) SearXng.Stop();
        string? error = await Updater.RollbackAsync(w, Swap);
        if (w is Tool.LlamaSwap or Tool.LlamaCpp) startingUntil = DateTime.Now.AddSeconds(30);
        if (error == null) host.Hint($"{name} ist auf {to} zurückgesetzt.", HintKind.Info);
        else await host.MessageAsync("Local AI Manager", $"{name}: Beim Zurückspielen gab es ein Problem.\n\n{error}", HintKind.Error);
        await Updater.CheckAsync();
        await host.RefreshDisplayAsync();
    }

    /// <summary>
    /// Neue Ports aus den Einstellungen übernehmen: speichern (ports.json, Chat und Translate auf diesem PC folgen) und die
    /// betroffenen Dienste auf den neuen Ports neu starten – llama-swap und Bild-MCP nur, wenn sich ihr Port ändert (Modelle
    /// werden dann entladen), SearXNG allein, wenn nur sein Port neu ist. Rückgabe: Fehlertext oder null.
    /// </summary>
    public async Task<string?> ChangePortsAsync(int swapPort, int mcpPort, int searchPort)
    {
        bool swapChanged = swapPort != SwapClient.Port || mcpPort != ImageMcp.Port, searchChanged = searchPort != SearXng.Port;
        if (!swapChanged && !searchChanged) return null;
        if (new[] { swapPort, mcpPort, searchPort }.Distinct().Count() < 3) return "llama-swap, Bild-MCP und SearXNG brauchen verschiedene Ports.";
        if (Updater.Running != null) return "Es läuft gerade ein Update – bitte danach noch einmal speichern.";
        // Neue Ports müssen frei sein (die eigenen alten Ports zählen nicht, sie werden gleich frei)
        int[] own = { SwapClient.Port, ImageMcp.Port, SearXng.Port };
        foreach (int p in new[] { swapPort, mcpPort, searchPort })
            if (!own.Contains(p) && !LocalPorts.IsFree(p)) return $"Port {p} ist belegt.";

        bool swapRunning = swapChanged && SwapClient.ProcessRunning();
        host.Hint(swapChanged ? "Ports werden geändert – llama-swap und Bild-MCP starten neu …" : "Port wird geändert – SearXNG startet neu …", HintKind.Info);
        if (swapRunning)
        {
            await Swap.UnloadAsync();
            await Task.Delay(1500);   // Modelle sauber beenden lassen, bevor llama-swap geht
            SwapClient.Exit();
            for (int i = 0; i < 20 && SwapClient.ProcessRunning(); i++) await Task.Delay(250);
        }
        if (swapChanged) ImageMcp.Stop();
        if (searchChanged) SearXng.Stop();
        try { LocalPorts.Save(swapPort, mcpPort, searchPort); }
        catch (Exception ex) { return "ports.json: " + ex.Message; }
        ManagerLog.Info($"Ports geändert: llama-swap {swapPort}, Bild-MCP {mcpPort}, SearXNG {searchPort}");
        if (swapChanged) ImageMcp.Restart();   // startet von selbst, sobald llama-swap läuft
        if (searchChanged) SearXng.Restart();  // startet beim nächsten Takt auf dem neuen Port
        if (swapRunning) await StartSwapAsync();
        host.Hint($"Ports geändert: llama-swap {swapPort}, Bild-MCP {mcpPort}, SearXNG {searchPort}. Chat und Translate auf diesem PC übernehmen sie; "
                  + "VS Code, Notebook und Firewall-Regeln bitte anpassen (Menü → VS-Code-Konfiguration …).", HintKind.Info);
        await host.RefreshDisplayAsync();
        return null;
    }

    /// <summary>KI stoppen, Programm bleibt offen.</summary>
    public async Task ExitAllAsync()
    {
        if (SwapClient.ProcessRunning()) await Swap.UnloadAsync();
        await Task.Delay(1500);   // Modelle sauber beenden lassen, bevor llama-swap geht
        SwapClient.Exit();
        ImageMcp.Stop();
        host.Hint("llama-swap, Bild-MCP und alle Modelle beendet.", HintKind.Info);
        await host.RefreshDisplayAsync();
    }

    public void RestartImageMcp()
    {
        ImageMcp.Restart();
        host.Hint(SwapClient.ProcessRunning() ? "Bild-MCP wird neu gestartet …" : "Bild-MCP startet, sobald llama-swap läuft.",
                  HintKind.Info);
        _ = host.RefreshDisplayAsync();
    }

    /// <summary>
    /// Adresse mit dem API-Key als Anmeldung (Basic: Benutzer egal, Passwort = Key), damit der Browser nicht fragt.
    /// llama-swap nimmt den Key so an; der Browser merkt sich die Anmeldung für 127.0.0.1:9292 bis zum Schließen.
    /// </summary>
    public string WithKey(string path)
    {
        if (Swap.Key.Length == 0) return SwapClient.Base + path;
        return $"http://lokalki:{Uri.EscapeDataString(Swap.Key)}@127.0.0.1:{SwapClient.Port}{path}";
    }

    /// <summary>Beim Beenden des Programms: alle Modelle entladen, llama-swap, Strata und Bild-MCP stoppen.</summary>
    public async Task ShutdownAsync()
    {
        try
        {
            if (SwapClient.ProcessRunning())
            {
                await Swap.UnloadAsync();
                await Task.Delay(1500);
                SwapClient.Exit();
            }
            else if (Setup.StrataPresent())
                await Task.Run(() => Platform.StopStrata(20000));
            ImageMcp.Stop();
            SearXng.Stop();
        }
        catch { }
    }

    /// <summary>System fährt herunter oder meldet ab: schnell alles stoppen.</summary>
    public void SessionEnding()
    {
        try
        {
            SwapClient.Exit();   // Windows: samt aller Kindprozesse (kein cmd/PowerShell bleibt offen)
            ImageMcp.Stop();
            SearXng.Stop();
            // Strata läuft als Kind von llama-swap und ist damit schon beendet; ein neues cmd zum Stoppen
            // würde beim Herunterfahren nur wieder eine Konsole öffnen. Unter Linux läuft der Dienst weiter.
            if (!OperatingSystem.IsWindows() && Setup.StrataPresent()) Platform.StopStrata(5000);
        }
        catch { }
    }

    public void Dispose()
    {
        comfy.Dispose();
        ImageMcp.Dispose();
        SearXng.Dispose();
        Swap.Dispose();
        textMonitor.Dispose();
        Updater.Dispose();
    }
}
