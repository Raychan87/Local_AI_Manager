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
            host.Hint(Lang.T("manager.llamaCppIsInstalled", have, Hardware.BackendName(Hardware.WantedBackend), Hardware.Summary())
                      + Lang.T("manager.statusWindowVersionsLlama"), HintKind.Warning);

        // In Strata (Launcher oder App) neu angelegte Presets gleich als Modell übernehmen
        bool ran = SwapClient.ProcessRunning();
        bool layoutChanged = await FlmModelFolderAsync();
        layoutChanged |= await LlamaLayoutAsync();   // llama-swap braucht danach das neue Makro „modelle“
        layoutChanged |= VideoModels();
        layoutChanged |= HealthTimeout();
        layoutChanged |= ActivityStore();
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
                host.Hint(Lang.T("manager.newStrataModelsAdded") + string.Join(", ", updated), HintKind.Info);
            // Linux: alte Einträge prüften /v1/models – neuere Strata-Versionen verlangen dort den API-Key
            List<string> repaired = Strata.FixHealthCheck();
            if (repaired.Count > 0)
                host.Hint(Lang.T("manager.strataModelsAdjustedStart") + string.Join(", ", repaired), HintKind.Info);
            return updated.Concat(repaired).ToList();
        }
        catch (Exception ex)
        {
            host.Hint(Lang.T("manager.strataPresetsNotAdded") + ex.Message, HintKind.Warning);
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
            if (added.Count > 0) host.Hint(Lang.T("manager.newFastflowlmModelsAdded") + string.Join(", ", added), HintKind.Info);
            List<string> moved = Flm.AdjustGroups();
            if (moved.Count > 0) host.Hint(Lang.T("manager.fastflowlmModelsAssignedTo") + string.Join(", ", moved), HintKind.Info);
            return added.Concat(moved).ToList();
        }
        catch (Exception ex)
        {
            host.Hint(Lang.T("manager.fastflowlmModelsNotAdded") + ex.Message, HintKind.Warning);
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
            if (await host.AskAsync("Local AI Manager", Lang.T("manager.strataIsNotInstalled")))
                await UpdateAsync(Tool.Strata);
            return;
        }
        string window = OperatingSystem.IsWindows() ? Lang.T("manager.aConsoleWindow") : Lang.T("manager.aTerminalWindow");
        if (!await host.ConfirmAsync(Lang.T("manager.localAiManagerStrata"),
                Lang.T("manager.theStrataLauncherOpens", window) +
                Lang.T("manager.newModelChooseSet") +
                Lang.T("manager.existingPresetsCanAlso") +
                Lang.T("manager.beforeThatAllModels") +
                Lang.T("manager.addsNewPresetsAutomatically")))
            return;

        host.Hint(Lang.T("manager.unloadingAllModelsAnd"), HintKind.Info);
        if (SwapClient.ProcessRunning()) await Swap.UnloadAsync();
        try { await Strata.LauncherAsync(); }
        catch (Exception ex) { host.Hint(ex.Message, HintKind.Error); return; }
        // Was der Launcher selbst gestartet hat, beenden – sonst belegt es die Grafikkarte neben llama-swap
        await Task.Run(() => Platform.StopStrata(30000));

        List<string> updated = await SyncStrataAsync();
        if (updated.Count == 0) host.Hint(Lang.T("manager.noNewStrataPresets"), HintKind.Info);
        await RestartSwapAsync();   // auch ohne neue: gelöschte Presets werden ausgeblendet
    }

    /// <summary>ComfyUI vorhanden? Sonst Installation anbieten. true = vorhanden.</summary>
    public async Task<bool> EnsureComfyAsync()
    {
        if (Setup.ComfyPresent()) return true;
        if (await host.AskAsync("Local AI Manager", Lang.T("manager.comfyuiIsNotInstalled")))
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
            bool move = await host.AskAsync(Lang.T("manager.fastflowlmModels"),
                Lang.T("manager.fromNowOnFastflowlm", wanted)
                + Lang.T("manager.theOldFolderContains", size / 1e9, current)
                + Lang.T("manager.noFastflowlmKeepsThe"));
            if (!move)
            {
                Setup.SetSetting("flm_model_folder", "keep");
                ManagerLog.Info("FastFlowLM-Modellordner: Nutzer behält " + current);
                return false;
            }
            host.Hint(Lang.T("manager.movingFastflowlmModels0", size / 1e9), HintKind.Info);
            try
            {
                int skipped = await Flm.MoveModelsAsync(current, wanted, new Progress<string>(ManagerLog.Info));
                if (skipped > 0)
                    host.Hint(Lang.T("manager.0EntriesAlreadyExisted", skipped, current), HintKind.Warning);
            }
            catch (Exception ex)
            {
                ManagerLog.Write("FastFlowLM-Modelle nicht (ganz) verschoben: " + ex);
                bool partly = Directory.Exists(wanted) && Directory.EnumerateFileSystemEntries(wanted).Any();
                host.Hint(Lang.T("manager.fastflowlmModelsNotFully") + ex.Message
                          + (partly ? Lang.T("manager.theRestIsStill", current) : Lang.T("manager.fastflowlmKeepsTheOld")), HintKind.Error);
                if (!partly) return false;   // nichts verschoben: alter Ordner bleibt gültig
            }
        }
        Flm.UseWantedModelFolder();
        RepairFlmModels();
        ManagerLog.Info($"FLM_MODEL_PATH = {Flm.WantedBaseFolder}, Modelle in {wanted} (vorher {current})");
        host.Hint(Lang.T("manager.fastflowlmNowStoresIts") + wanted, HintKind.Info);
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
            host.Hint(Lang.T("manager.0FastflowlmModelsMoved", moved, Flm.WantedModelFolder), HintKind.Info);
            return true;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("FastFlowLM-Modelle nicht nach models verschoben: " + ex);
            host.Hint(Lang.T("manager.fastflowlmModelsNotMoved") + ex.Message, HintKind.Error);
            return false;
        }
    }

    /// <summary>
    /// Zeitlimit von llama-swap fürs Laden: alte Vorgabe 900 s auf 7200 s anheben. Strata braucht nach einem Engine-Update
    /// oder beim Tuning länger; das normale Limit (15 Min.) setzen strata-serve.ps1/.sh jetzt selbst und lassen es nur bei
    /// diesen langen Schritten weg. Ein von Hand gesetzter anderer Wert bleibt. true = config.yaml geändert.
    /// </summary>
    private static bool HealthTimeout()
    {
        try
        {
            if (!File.Exists(Paths.SwapConfig)) return false;
            string text = File.ReadAllText(Paths.SwapConfig);
            var old = new Regex(@"(?m)^healthCheckTimeout:\s*900\b[^\r\n]*");
            if (!old.IsMatch(text)) return false;
            ConfigFile.SaveText(old.Replace(text,
                "healthCheckTimeout: 7200   # höchstens 2 Std. (Strata-Engine-Update, Tuning); das normale Limit (15 Min.) setzt strata-serve selbst", 1));
            ManagerLog.Info("config.yaml: healthCheckTimeout 900 → 7200 (normales Limit jetzt in strata-serve)");
            return true;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("healthCheckTimeout nicht angepasst: " + ex.Message);
            return false;
        }
    }

    /// <summary>Datei, in der llama-swap die Aktivität speichert (store.path, relativ zum Local_AI-Ordner).</summary>
    public const string ActivityStorePath = "Data/llama-swap/activity.sqlite";

    /// <summary>
    /// Aktivität von llama-swap (Anfragen, Token/s) dauerhaft speichern: fehlt „store:“ in config.yaml, wird es einmalig
    /// eingetragen (store.path, SQLite, seit llama-swap v236). Ohne bleibt die Aktivität nur im Speicher und ist nach jedem
    /// Neustart weg. Mitschnitte (Anfrage- und Antworttexte) werden bewusst nicht gespeichert. Ein eigener store-Block bleibt.
    /// true = config.yaml geändert.
    /// </summary>
    private static bool ActivityStore()
    {
        try
        {
            if (!File.Exists(Paths.SwapConfig)) return false;
            string text = File.ReadAllText(Paths.SwapConfig);
            if (Regex.IsMatch(text, @"(?m)^store:")) return false;
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            string block = "# Aktivität (Anfragen, Token/s) dauerhaft in SQLite – bleibt über Neustarts erhalten. Mitschnitte (Inhalte) nur im Speicher." + nl
                           + "store:" + nl + "  path: " + ActivityStorePath + nl + nl;
            // vor „macros:“ bzw. „models:“ einfügen (oben bei den allgemeinen Einstellungen)
            Match at = Regex.Match(text, @"(?m)^(macros|models):");
            if (!at.Success) return false;
            ConfigFile.SaveText(text.Insert(at.Index, block));
            ManagerLog.Info("config.yaml: store.path " + ActivityStorePath + " eingetragen (Aktivität bleibt über Neustarts)");
            return true;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("store.path nicht eingetragen: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// llama.cpp-Modelle mit Video und Ton: Video für schon eingetragene Modelle einmalig aus der mmproj schätzen
    /// (metadata.video, Einstellung video_meta = 2; 2 = mit Gemma 4), Ton bei jedem Start laut mmproj (metadata.audio),
    /// und --video-ffmpeg-dir passend zu ffmpeg setzen (z. B. ffmpeg erst später geladen). true = config.yaml geändert.
    /// </summary>
    private bool VideoModels()
    {
        try
        {
            if (!File.Exists(Paths.SwapConfig)) return false;
            bool first = Setup.Setting("video_meta") != "2";
            var changed = new List<(string Id, List<string> Lines, string? Group)>();
            var guessed = new List<string>();
            foreach (ConfigFile.Model m in ConfigFile.Models().Where(m => m.Kind == "llama.cpp"))
            {
                if (ConfigFile.Block(m.Id) is not List<string> block) continue;
                LlamaSettings e = LlamaSettings.FromBlock(block);
                if (e.MmprojPath == null) continue;
                bool audio = e.MmprojFile is string f && File.Exists(f) ? LlamaModels.HasAudio(f) : e.AudioMeta;
                bool audioChanged = audio != e.AudioMeta;
                e.AudioMeta = audio;
                bool guess = first && e.VisionMeta && !e.VideoMeta && LlamaModels.GuessVideo(e.MmprojFile);
                if (guess) e.VideoMeta = true;
                if (!e.VideoMeta && !audioChanged) continue;
                List<string> updated = e.ApplyBlock(block);
                if (updated.SequenceEqual(block)) continue;
                changed.Add((m.Id, updated, null));
                if (guess) guessed.Add(ModelBlock.WithoutPrefix(e.Name));
            }
            ConfigFile.ReplaceBlocks(changed);
            if (first) Setup.SetSetting("video_meta", "2");
            if (changed.Count > 0) ManagerLog.Info($"Video-/Ton-Modelle: {changed.Count} Einträge angepasst ({string.Join(", ", changed.Select(c => c.Id))})");
            if (guessed.Count > 0) host.Hint(Lang.T("manager.videoModels", string.Join(", ", guessed)), HintKind.Info);
            return changed.Count > 0;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("Video-Modelle nicht eingetragen: " + ex);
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
            if (moved > 0) host.Hint(Lang.T("manager.llamaCppModelsAre", moved), HintKind.Info);
            return true;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("llama.cpp-Ablage nicht umgestellt: " + ex);
            host.Hint(Lang.T("manager.llamaCppModelsNot") + ex.Message + Lang.T("manager.everythingStaysAsBefore"), HintKind.Warning);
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
            && !await host.AskAsync("Local AI Manager", Lang.T("manager.rightNow0N", why) +
                                                        Lang.T("manager.orARunningRequest")))
            return;
        ManagerLog.Info("Neustart von llama-swap von Hand (vorgemerkt war: " + (restartWaitingFor ?? "–") + ")");
        await RestartSwapAsync();
        host.Hint(Lang.T("manager.llamaSwapRestartedNew"), HintKind.Info);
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
            host.Hint(Lang.T("manager.llamaSwapRestartedNew"), HintKind.Info);
        }
        catch (Exception ex) { ManagerLog.Write("vorgemerkter Neustart von llama-swap: " + ex.Message); }
        finally { autoRestarting = false; }
    }

    /// <summary>Warum llama-swap gerade nicht neu starten soll (null = frei). Modelle in Gruppen mit persistent
    /// (cpu, npu) zählen nicht: sie bleiben geladen, bis llama-swap endet – sonst käme der Neustart nie.</summary>
    private static string? BusyReason(AppState? z)
    {
        if (z == null) return null;
        if (z.Mcp is { Running: true } || z.Comfy is { Computing: true } || z.Comfy is { Queued: > 0 }) return Lang.T("manager.imageInProgress");
        if (z.TextLive != null) return Lang.T("manager.requestRunning");
        if (ModelTest.Current != null) return Lang.T("manager.testRunning");
        if (z.Models.Any(m => m.Switching)) return Lang.T("manager.modelIsLoading");
        RunningModel? loaded = z.Models.FirstOrDefault(m => m.Id == "comfyui_auto" || !Persistent(m.Id));
        return loaded == null ? null : Lang.T("status.modelLoaded", loaded.Id == "comfyui_auto" ? "ComfyUI" : loaded.DisplayName);
    }

    /// <summary>Modell einer Gruppe mit persistent (cpu, npu): belegt die Grafikkarte nicht und bleibt geladen.</summary>
    private static bool Persistent(string id)
    {
        try { return ConfigFile.GroupOf(id) is "cpu" or "npu"; }
        catch (IOException) { return false; }
    }

    private bool comfyLoading;

    /// <summary>
    /// Vor „ComfyUI (Browser)“: ComfyUI laden, falls es nicht läuft, und erst dann den Browser öffnen (true).
    /// Liegt ein anderes Modell auf der Grafikkarte, wird vorher gefragt (Entscheidung des Nutzers 12.12.2026);
    /// llama-swap tauscht es beim Laden selbst aus (gemeinsame exklusive Gruppe gpu).
    /// </summary>
    public async Task<bool> PrepareComfyBrowserAsync()
    {
        if (comfyLoading) { host.Hint(Lang.T("manager.comfyLoading"), HintKind.Info); return false; }
        if (!await Swap.RunningAsync()) { host.Hint(Lang.T("manager.comfyNeedsServices"), HintKind.Warning); return false; }
        List<RunningModel> current = await Swap.CurrentAsync() ?? new();
        if (current.FirstOrDefault(m => m.Id == "comfyui_auto") is { Ready: true }) return true;
        // Kapazitäts-Router: ComfyUI passt neben die Modelle (Leerlauf ~200 MB), daher keine Frage
        RunningModel? other = GpuRouter.Active ? null : current.FirstOrDefault(m => m.Id != "comfyui_auto" && !Persistent(m.Id));
        if (other != null && !await host.AskAsync("Local AI Manager", Lang.T("manager.comfyReplace", other.DisplayName)))
            return false;
        comfyLoading = true;
        try
        {
            host.Hint(Lang.T("manager.comfyLoading"), HintKind.Info);
            _ = host.RefreshDisplayAsync();
            if (await Swap.LoadAsync("comfyui_auto") is string error)
            {
                host.Hint(Lang.T("manager.comfyLoadFailed", error), HintKind.Error);
                return false;
            }
            // /upstream/ antwortet, sobald ComfyUI erreichbar ist; zur Sicherheit noch auf „ready“ warten
            for (int i = 0; i < 30; i++)
            {
                if ((await Swap.CurrentAsync())?.FirstOrDefault(m => m.Id == "comfyui_auto") is { Ready: true }) return true;
                await Task.Delay(1000);
            }
            host.Hint(Lang.T("manager.comfyLoadFailed", Lang.T("manager.comfyNotReady")), HintKind.Error);
            return false;
        }
        finally
        {
            comfyLoading = false;
            _ = host.RefreshDisplayAsync();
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
            z.LastSearch = SearXng.LastSearch;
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
            z.ProgramUpdateText = Updater.ProgramUpdateText;
            z.VersionsChecked = Updater.CheckedAt;
            z.UpdateRunning = Updater.Running;
            z.UpdateText = Updater.ProgressInfo;
            // nach einem GitHub-Limit: erst nach der Freigabe wieder (Updater.RecheckAt)
            bool due = Updater.CheckedAt == DateTime.MinValue
                ? DateTime.Now - started > TimeSpan.FromSeconds(20)
                : Updater.RecheckAt is DateTime recheck ? DateTime.Now >= recheck
                : DateTime.Now - Updater.CheckedAt > VersionCheckInterval;
            if (due && Updater.Running == null) _ = Updater.CheckAsync(force: Updater.RecheckAt != null);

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
            host.Hint(Lang.T("manager.llamaSwapWasRunning"), HintKind.Warning);
            SwapClient.Exit();
            for (int i = 0; i < 20 && SwapClient.ProcessRunning(); i++) await Task.Delay(250);
            if (SwapClient.ProcessRunning())
            {
                ManagerLog.Write("hängender llama-swap-Prozess ließ sich nicht beenden");
                host.Hint(Lang.T("manager.aHangingLlamaSwap"), HintKind.Error);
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
                host.Hint(Lang.T("manager.port0IsIn", SwapClient.Port)
                          + Lang.T("manager.chooseAnotherPortIn"), HintKind.Error);
                return;
            }
            ManagerLog.Info($"starte llama-swap: {SwapClient.Exe} (vorhanden: {File.Exists(SwapClient.Exe)}), config.yaml vorhanden: {File.Exists(Paths.SwapConfig)}");
            if (!SwapClient.Launch())
            {
                ManagerLog.Write("Start nicht möglich: Programm oder config.yaml fehlt");
                host.Hint(File.Exists(Paths.SwapConfig) ? Path.GetFileName(SwapClient.Exe) + Lang.T("manager.notFoundIn") + Paths.SwapFolder
                                                        : Lang.T("manager.configYamlMissing") + Paths.SwapConfig, HintKind.Error);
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
                host.Hint(Lang.T("manager.llamaSwapStoppedRight", code) + (SwapClient.LastLine is string z ? ": " + z : "")
                          + " – Log: " + Paths.Log("llama-swap.log"), HintKind.Error);
            }
        }
        catch (Exception ex)
        {
            ManagerLog.Write("llama-swap startet nicht: " + ex);
            host.Hint(Lang.T("manager.llamaSwapDoesNot") + ex.Message + " (" + SwapClient.Exe + ")", HintKind.Error);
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
        host.Hint(Lang.T("manager.unloadingAllModels"), HintKind.Info);
        await Swap.UnloadAsync();
        host.Hint(Lang.T("manager.graphicsCardIsFree"), HintKind.Info);
        await host.RefreshDisplayAsync();
    }

    public async Task LoadModelAsync(string id)
    {
        host.Hint(Lang.T("manager.loading0OtherModels", id), HintKind.Info);
        _ = host.RefreshDisplayAsync();
        string? error = await Swap.LoadAsync(id);
        host.Hint(error == null ? Lang.T("manager.0IsLoaded", id) : Lang.T("manager.0CouldNotBe", id, error),
                  error == null ? HintKind.Info : HintKind.Error);
        await host.RefreshDisplayAsync();
    }

    public async Task UnloadModelAsync(string id)
    {
        string? error = await Swap.UnloadAsync(id);
        if (error != null) host.Hint(Lang.T("manager.0NotUnloaded1", id, error), HintKind.Error);
        await host.RefreshDisplayAsync();
    }

    public async Task CheckUpdatesAsync()
    {
        await Updater.CheckAsync();
        host.ShowStatus();
    }

    private bool programsUpdating;

    /// <summary>
    /// Knopf „Aktualisieren“ (nur Windows): alle veralteten eigenen Programme laden und tauschen. Läuft Chat oder Translate,
    /// wird gefragt, geschlossen und danach neu gestartet. true = der Manager selbst wurde getauscht und muss neu starten.
    /// </summary>
    /// <param name="only">Nur dieses Programm (manager, chat, translate), wie „→ … (Update)“ bei den Werkzeugen; null = alle.</param>
    public async Task<bool> UpdateProgramsAsync(string? only = null)
    {
        if (programsUpdating) return false;
        programsUpdating = true;
        void Changed() => _ = host.RefreshDisplayAsync();
        var closed = new List<(string Exe, bool Window)>();
        try
        {
            if (Updater.Running != null) { host.Hint(Lang.T("update.programBusy"), HintKind.Info); return false; }
            List<ProgramAsset> list = await Updater.FindProgramUpdatesAsync();
            if (only != null) list = list.Where(a => a.Key.Equals(only, StringComparison.OrdinalIgnoreCase)).ToList();
            if (list.Count == 0) { host.Hint(Lang.T("update.programNone"), HintKind.Info); return false; }
            bool self = list.Any(a => a.Key == "manager");
            var open = list.Where(a => a.Key != "manager" && Updater.RunningProgram(a.Exe).Count > 0).ToList();
            string text = Lang.T("update.programAsk", string.Join("\n", list.Select(a => $"{a.Name}: {a.Installed} → {a.Version}")));
            if (open.Count > 0) text += "\n\n" + Lang.T("update.programAskClose", string.Join(", ", open.Select(a => a.Name)));
            if (self) text += "\n\n" + Lang.T("update.programAskManager");
            if (!await host.AskAsync("Local AI Manager", text)) return false;

            string folder = Path.Combine(Paths.Downloads, "update");
            await Updater.DownloadProgramsAsync(list, folder, Changed);
            foreach (ProgramAsset a in open)
            {
                List<Process> running = Updater.RunningProgram(a.Exe);
                bool window = running.Any(p => p.MainWindowHandle != IntPtr.Zero);
                foreach (Process p in running)
                    using (p)
                    {
                        p.CloseMainWindow();
                        if (!await Task.Run(() => p.WaitForExit(5000))) p.Kill();   // z. B. im Tray: Fenster schließen beendet nicht
                        await p.WaitForExitAsync();
                    }
                closed.Add((a.Exe, window));
            }
            Updater.SwapPrograms(list, folder);
            host.Hint(Lang.T("update.programDone"), HintKind.Info);
            return self;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("Programm-Update: " + ex);
            await host.MessageAsync("Local AI Manager", Lang.T("update.programFailed", ex.Message), HintKind.Error);
            return false;
        }
        finally
        {
            // auch nach einem Fehler wieder starten, was geschlossen wurde; Translate ohne Fenster kommt wieder ins Tray
            foreach (var (exe, window) in closed)
                try
                {
                    var start = new ProcessStartInfo(Path.Combine(Paths.Root, exe + ".exe")) { UseShellExecute = false, WorkingDirectory = Paths.Root };
                    if (!window && exe == "Local_AI_Translate") start.ArgumentList.Add("--tray");
                    Process.Start(start)?.Dispose();
                }
                catch (Exception ex) { ManagerLog.Write($"{exe} nicht neu gestartet: {ex.Message}"); }
            programsUpdating = false;
            Updater.ProgramUpdateText = null;
            _ = Updater.CheckAsync();
            Changed();
        }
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
            ? Lang.T("manager.askInstall", name, v?.IsNew ?? "", Updater.Description(w))
              + (w is Tool.ComfyUI or Tool.Strata or Tool.ExLlama or Tool.Flm or Tool.Basalt ? Lang.T("manager.nNllamaSwapIs") : "")
            : v is { RestOnly: true, Tool: Tool.ComfyUI }
              ? Lang.T("manager.askComfyPackages", v.Installed, v.Rest!.Details)
                + Lang.T("manager.comfyuiIsUnloadedFor") + Lang.T("manager.keepWindowOpen")
            : v is { RestOnly: true }
              ? (v.Rest!.Details.Length > 0 ? Lang.T("manager.askStrataEngines", v.Rest.Details) : Lang.T("manager.askStrataRetry"))
                + Lang.T("manager.strataIsStoppedFor")
            : Lang.T("manager.askUpdate", name, v?.Installed ?? "?", v?.IsNew ?? Lang.T("manager.newestVersion"))
              + (w == Tool.ComfyUI ? Lang.T("manager.comfyuiIsUnloadedFor") + Lang.T("manager.keepWindowOpen")
                 : w == Tool.Strata ? Lang.T("manager.strataIsStoppedFor")
                 : w == Tool.ExLlama ? Lang.T("manager.allModelsAreUnloaded")
                 : w == Tool.Ffmpeg ? Lang.T("manager.theOldVersionIs")
                 : w == Tool.Flm ? Lang.T("manager.theNpuModelsAre")
                 : w == Tool.SearXng ? Lang.T("manager.webSearchIsOff")
                 : w == Tool.LlamaCpp && v?.IsNew is string n && Regex.IsMatch(n, @"\s(CUDA|Vulkan|CPU)") ?
                     Lang.T("manager.theVariantForThis", Hardware.Summary())
                 : Lang.T("manager.allModelsAreUnloaded2"))
              + (w == Tool.LlamaCpp ? Lang.T("manager.ntheOldVersionIs") : "")
              + (w == Tool.LlamaSwap ? Lang.T("manager.ntheOldVersionIs2", swapExe) : "");
        if (!await host.AskAsync(updated ? Lang.T("manager.localAiManagerInstallation") : "Local AI Manager – Update", text))
            return;
        if (updated && !Updater.Required(w))   // ab jetzt gewollt: wieder im Startdialog anbieten
        {
            HashSet<string> list = Setup.DontAsk;
            if (list.Remove(w.ToString())) Setup.DontAsk = list;
        }
        host.Hint(Lang.T(updated ? "manager.installing" : "manager.updating", name), HintKind.Info);
        host.ShowStatus();
        if (w == Tool.SearXng) SearXng.Stop();   // Dateien freigeben; startet danach von selbst wieder
        string? error = await Updater.RefreshAsync(w, Swap);
        if (w is Tool.LlamaSwap or Tool.LlamaCpp || (updated && w is Tool.ComfyUI or Tool.Strata or Tool.ExLlama or Tool.Flm or Tool.Basalt))
            startingUntil = DateTime.Now.AddSeconds(30);
        if (error == null)
            host.Hint(Lang.T(updated ? "manager.installed" : "manager.updated", name)
                      + (updated && w == Tool.Strata ? Lang.T("manager.setUpAModel") : "")
                      + (updated && w == Tool.ExLlama && OperatingSystem.IsWindows() ? Lang.T("manager.modelsRightClickModels") : "")
                      + (updated && w == Tool.Flm ? Lang.T("manager.loadModelsMenuNpu") : "")
                      + (updated && w == Tool.Basalt ? Lang.T("basalt.installedHint") : "")
                      + (updated && w == Tool.SearXng ? Lang.T("manager.fromNowOnThe", SearXng.Port) : ""), HintKind.Info);
        else
            await host.MessageAsync("Local AI Manager", Lang.T(updated ? "manager.installFailed" : "manager.updateFailed", name, error),
                                    HintKind.Error);
        await Updater.CheckAsync();
        // „strata update“ kann ohne Fehler enden und die Engines trotzdem alt lassen (z. B. Rückfrage im Fenster verneint)
        if (w == Tool.Strata && error == null && Updater.Lines.FirstOrDefault(x => x.Tool == w) is { RestOnly: true })
            host.Hint(Lang.T("manager.strataEnginesStillOld"), HintKind.Warning);
        await host.RefreshDisplayAsync();
    }

    /// <summary>Werkzeug deinstallieren – Dialog mit Häkchen für Modelle und config.yaml-Einträge.</summary>
    public async Task UninstallAsync(Tool w)
    {
        if (!Updater.Uninstallable(w) || Updater.Running != null) return;
        string name = Updater.GetName(w);
        host.Hint(Lang.T("manager.0DeterminingSize", name), HintKind.Info);
        UninstallPlan plan = await Task.Run(() => Updater.Plan(w));
        List<string> old = Updater.OldVersions(w);
        long oldBytes = await Task.Run(() => Updater.Size(old));

        var text = new System.Text.StringBuilder(Lang.T("manager.reallyUninstall0N", name));
        if (plan.Program.Count == 0 && old.Count == 0) text.Append(Lang.T("manager.noProgramFilesFound"));
        else if (w == Tool.ComfyUI)
            text.Append(Lang.T("manager.0ProgramAndPython", Updater.Rel(Paths.ComfyUI), Updater.SizeText(plan.ProgramBytes)));
        else
            foreach (string p in plan.Program) text.Append($"  {Updater.Rel(p)}\n");
        if (w != Tool.ComfyUI && plan.ProgramBytes > 0) text.Append(Lang.T("manager.totalSize", Updater.SizeText(plan.ProgramBytes)));
        foreach (string p in old) text.Append(Lang.T("manager.0OldVersionN", Updater.Rel(p)));
        if (old.Count > 0) text.Append(Lang.T("manager.oldVersionsTogether0", Updater.SizeText(oldBytes)));
        if (w == Tool.Strata && OperatingSystem.IsWindows()) text.Append(Lang.T("manager.theStrataEntryIn"));
        if (w == Tool.Flm) text.Append(OperatingSystem.IsWindows() ? Lang.T("manager.viaTheWindowsUninstaller")
                                                                   : Lang.T("manager.thePackageViaApt"));
        if (plan.Kept.Count > 0)
            text.Append(Lang.T("manager.nstaysN") + string.Join(", ", plan.Kept.Select(Path.GetFileName)) + Lang.T("manager.in") + Updater.Rel(Path.Combine(Paths.ComfyUI, "ComfyUI")) + ")\n"
                        + Lang.T("manager.aLaterReinstallationTakes"));
        text.Append(Lang.T("manager.nthisCannotBeUndone"));

        var options = new List<(string Label, string? Hint)>();
        int modelIndex = -1, entryIndex = -1;
        if (plan.Models.Count > 0)
        {
            modelIndex = options.Count;
            options.Add((Lang.T("manager.alsoDeleteTheModels"), $"{plan.ModelLabel}, {Updater.SizeText(plan.ModelBytes)}"
                         + (w == Tool.ComfyUI ? Lang.T("manager.withoutTheCheckMark") : "")));
        }
        if (plan.Entries.Count > 0)
        {
            entryIndex = options.Count;
            options.Add((Lang.T("manager.alsoRemoveThe0", plan.Entries.Count),
                         string.Join(", ", plan.Entries.Take(6)) + (plan.Entries.Count > 6 ? ", …" : "")
                         + Lang.T("manager.withoutTheCheckMark2")
                         + Lang.T("manager.doNotComeBack")));
        }

        bool[]? choice = await host.ChooseAsync(Lang.T("manager.localAiManagerUninstall"), text.ToString(), options, Lang.T("manager.uninstall"));
        if (choice == null) return;
        bool models = modelIndex >= 0 && choice[modelIndex];
        bool entries = entryIndex >= 0 && choice[entryIndex];

        host.Hint(Lang.T("manager.uninstalling0ProgressIn", name), HintKind.Info);
        host.ShowStatus();
        if (w == Tool.ComfyUI) ImageMcp.Stop();   // der Bild-MCP läuft mit dem Python von ComfyUI
        if (w == Tool.SearXng) SearXng.Stop();
        string? error = await Updater.UninstallAsync(plan, models, entries, Swap);
        startingUntil = DateTime.Now.AddSeconds(30);
        if (error == null) host.Hint(Lang.T("manager.0IsUninstalled", name), HintKind.Info);
        else await host.MessageAsync("Local AI Manager", Lang.T("manager.0NotEverythingCould", name, error)
                                     + Lang.T("manager.isAProgramStill"), HintKind.Error);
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
        if (!await host.AskAsync(Lang.T("manager.localAiManagerDelete"),
                Lang.T("manager.deleteOldVersionsOf", name, list, Updater.SizeText(bytes))))
            return;
        string? error = await Updater.DeleteOldAsync(w);
        if (error == null) host.Hint(Lang.T("manager.oldVersionsOf0", name, Updater.SizeText(bytes)), HintKind.Info);
        else await host.MessageAsync("Local AI Manager", Lang.T("manager.0NotEverythingCould2", name, error), HintKind.Error);
        await host.RefreshDisplayAsync();
    }

    /// <summary>Alte Version (…_alt) zurückspielen – nach Rückfrage mit Versionen und Größe; die aktuelle Version wird gelöscht.</summary>
    public async Task RollbackAsync(Tool w)
    {
        if (Updater.Running != null || Updater.RollbackSource(w) == null) return;
        VersionRow? v = Updater.Lines.FirstOrDefault(x => x.Tool == w);
        string name = Updater.GetName(w);
        string to = v?.Previous ?? Lang.T("manager.theOldVersion");
        List<string> current = await Task.Run(() => Updater.RollbackRemoves(w));
        long bytes = await Task.Run(() => Updater.Size(current));
        string terminal = OperatingSystem.IsWindows() ? Lang.T("manager.consoleWindow") : Lang.T("manager.terminalWindow");

        var text = new System.Text.StringBuilder(Lang.T("manager.askRollback", name, v?.Installed ?? "?", to));
        if (current.Count > 0)
        {
            text.Append(Lang.T("manager.theCurrentVersionWill"));
            if (w is Tool.ComfyUI) text.Append(Lang.T("manager.0ProgramAndPython2", Updater.Rel(Paths.ComfyUI)));
            else if (w is Tool.ExLlama) text.Append(Lang.T("manager.0SourceCodeWithout", Updater.Rel(Paths.TabbyApi)));
            else if (w is Tool.SearXng) text.Append(Lang.T("manager.0SourceCodeWithout2", Updater.Rel(SearXng.Folder)));
            else foreach (string p in current) text.Append($"  {Updater.Rel(p)}\n");
            text.Append(Lang.T("manager.totalSize", Updater.SizeText(bytes)) + "\n");
        }
        text.Append(w switch
        {
            Tool.LlamaSwap or Tool.LlamaCpp => Lang.T("manager.allModelsAreUnloaded3"),
            Tool.ExLlama => Lang.T("manager.allModelsAreUnloaded4", terminal),
            Tool.ComfyUI => Lang.T("manager.comfyuiIsUnloadedModels"),
            Tool.SearXng => Lang.T("manager.webSearchIsOff2", terminal),
            _ => "",
        });
        text.Append(Lang.T("manager.thisCannotBeUndone"));
        if (!await host.AskAsync(Lang.T("manager.localAiManagerRestore"), text.ToString()))
            return;

        host.Hint(Lang.T("manager.resetting0To1", name, to), HintKind.Info);
        host.ShowStatus();
        if (w == Tool.ComfyUI) ImageMcp.Stop();   // der Bild-MCP läuft mit dem Python von ComfyUI; startet danach von selbst wieder
        if (w == Tool.SearXng) SearXng.Stop();
        string? error = await Updater.RollbackAsync(w, Swap);
        if (w is Tool.LlamaSwap or Tool.LlamaCpp) startingUntil = DateTime.Now.AddSeconds(30);
        if (error == null) host.Hint(Lang.T("manager.0IsResetTo", name, to), HintKind.Info);
        else await host.MessageAsync("Local AI Manager", Lang.T("manager.0ThereWasA", name, error), HintKind.Error);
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
        if (new[] { swapPort, mcpPort, searchPort }.Distinct().Count() < 3) return Lang.T("manager.llamaSwapImageMcp");
        if (Updater.Running != null) return Lang.T("manager.anUpdateIsRunning");
        // Neue Ports müssen frei sein (die eigenen alten Ports zählen nicht, sie werden gleich frei)
        int[] own = { SwapClient.Port, ImageMcp.Port, SearXng.Port };
        foreach (int p in new[] { swapPort, mcpPort, searchPort })
            if (!own.Contains(p) && !LocalPorts.IsFree(p)) return Lang.T("manager.port0IsIn2", p);

        bool swapRunning = swapChanged && SwapClient.ProcessRunning();
        host.Hint(swapChanged ? Lang.T("manager.changingPortsLlamaSwap") : Lang.T("manager.changingPortSearxngRestarts"), HintKind.Info);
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
        catch (Exception ex)
        {
            // nicht gespeichert: alles auf den alten Ports wieder starten
            ManagerLog.Write("ports.json nicht gespeichert: " + ex.Message);
            if (swapChanged) ImageMcp.Restart();
            if (searchChanged) SearXng.Restart();
            if (swapRunning) await StartSwapAsync();
            await host.RefreshDisplayAsync();
            return "ports.json: " + ex.Message;
        }
        ManagerLog.Info($"Ports geändert: llama-swap {swapPort}, Bild-MCP {mcpPort}, SearXNG {searchPort}");
        if (swapChanged) ImageMcp.Restart();   // startet von selbst, sobald llama-swap läuft
        if (searchChanged) SearXng.Restart();  // startet beim nächsten Takt auf dem neuen Port
        if (swapRunning) await StartSwapAsync();
        host.Hint(Lang.T("manager.portsChangedLlamaSwap", swapPort, mcpPort, searchPort)
                  + Lang.T("manager.pleaseAdjustVsCode"), HintKind.Info);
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
        host.Hint(Lang.T("manager.llamaSwapImageMcp2"), HintKind.Info);
        await host.RefreshDisplayAsync();
    }

    public void RestartImageMcp()
    {
        ImageMcp.Restart();
        host.Hint(SwapClient.ProcessRunning() ? Lang.T("manager.restartingImageMcp") : Lang.T("manager.imageMcpStartsAs"),
                  HintKind.Info);
        _ = host.RefreshDisplayAsync();
    }

    /// <summary>
    /// Adresse einer Seite von llama-swap (Oberfläche, ComfyUI), ohne Key. Seit llama-swap v281 meldet man sich im
    /// Formular der Oberfläche an (Sitzung bis zum Neustart von llama-swap, gilt auch für /comfyui/); ein Key in der
    /// Adresse lässt die Oberfläche mit „Could not connect“ scheitern (geprüft 12.12.2026).
    /// </summary>
    public string SwapUrl(string path) => SwapClient.Base + path;

    private ComfyProxy? comfyProxy;

    /// <summary>
    /// Adresse für „ComfyUI (Browser)“: die eigene Weiterleitung (127.0.0.1:9297), die den Key anhängt – keine Anmeldung
    /// im Browser nötig. null, wenn sie nicht startet (dann bleibt /comfyui/ mit Anmeldung).
    /// </summary>
    public string? ComfyBrowserUrl()
    {
        try
        {
            comfyProxy ??= new ComfyProxy(() => SwapClient.Port, () => Swap.Key);
            comfyProxy.Start();
            return comfyProxy.Url;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("ComfyUI-Weiterleitung startet nicht: " + ex.Message);
            return null;
        }
    }

    /// <summary>So lange bleibt der Key für die Anmeldung im Browser in der Zwischenablage.</summary>
    public static readonly TimeSpan SignInKeyTime = TimeSpan.FromSeconds(60);

    /// <summary>Beim Beenden des Programms: alle Modelle entladen, llama-swap, Strata und Bild-MCP stoppen.</summary>
    public async Task ShutdownAsync()
    {
        comfyProxy?.Dispose();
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
