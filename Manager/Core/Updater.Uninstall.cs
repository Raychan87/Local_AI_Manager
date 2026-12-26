using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Local_AI_Manager;

/// <summary>Klickfelder der Versionszeilen im Statusfenster.</summary>
internal enum ToolAction { Update, Uninstall, DeleteOld, Rollback, OpenRepo }

/// <summary>
/// Was beim Deinstallieren eines Werkzeugs gelöscht würde: Programm (immer), Modelle und config.yaml-Einträge (je nach Wahl).
/// Größen in Bytes; Kept = was ausdrücklich erhalten bleibt (für den Dialog).
/// </summary>
internal sealed record UninstallPlan(
    Tool Tool,
    List<string> Program, long ProgramBytes,
    List<string> Models, long ModelBytes, int ModelCount, string ModelLabel,
    List<string> Entries,
    List<string> Kept);

/// <summary>Deinstallieren und alte Versionen (…_alt) löschen.</summary>
internal sealed partial class Updater
{
    /// <summary>Ordner in ComfyUI\, die beim Deinstallieren immer bleiben (eigene Knoten, Ausgabe, Einstellungen).</summary>
    private static readonly string[] ComfyKeep = { "custom_nodes", "output", "user" };
    private const string ComfyModels = "models";

    private static string ToolsFolder => Path.Combine(Paths.Root, "Tools");

    /// <summary>Lässt sich das Werkzeug über den Manager entfernen? (llama-swap ist Pflicht, ffmpeg unter Linux Systempaket.)</summary>
    public static bool Uninstallable(Tool w) => !Required(w) && Installable(w);

    /// <summary>Alte Versionen, die ein Update angelegt hat (Ordner bzw. bei llama-swap die Datei .alt).</summary>
    public static List<string> OldVersions(Tool w)
    {
        var list = new List<string>();
        void Folder(string p) { if (Directory.Exists(p)) list.Add(p); }
        try
        {
            switch (w)
            {
                case Tool.LlamaSwap:
                    if (File.Exists(SwapClient.Exe + ".alt")) list.Add(SwapClient.Exe + ".alt");
                    break;
                case Tool.LlamaCpp: Folder(Paths.LlamaCpp + "_alt"); break;
                case Tool.Ffmpeg: Folder(Path.Combine(ToolsFolder, "ffmpeg_alt")); break;
                case Tool.ExLlama: Folder(Paths.TabbyApi + "_alt"); break;
                case Tool.SearXng: Folder(SearXng.Folder + "_alt"); break;
                case Tool.Basalt: Folder(Basalt.Folder + "_alt"); break;
                case Tool.ComfyUI:
                    if (Directory.Exists(ToolsFolder))
                        list.AddRange(Directory.GetDirectories(ToolsFolder, "ComfyUI_alt*").OrderBy(d => d));
                    break;
            }
        }
        catch { }
        return list;
    }

    /// <summary>Zusammenstellen, was beim Deinstallieren gelöscht würde (liest Ordnergrößen – im Hintergrund aufrufen).</summary>
    public static UninstallPlan Plan(Tool w)
    {
        var program = new List<string>();
        var models = new List<string>();
        var kept = new List<string>();
        int modelCount = 0;
        string modelLabel = "";
        string kind = "";
        void Add(List<string> list, string p) { if (Directory.Exists(p) || File.Exists(p)) list.Add(p); }

        switch (w)
        {
            case Tool.LlamaCpp:
                Add(program, Paths.LlamaCpp);
                kind = "llama.cpp";
                if (Directory.Exists(LlamaModels.ModelFolder))
                {
                    // je Modell ein Ordner; dazu lose Dateien der alten Ablage
                    models.AddRange(Directory.GetDirectories(LlamaModels.ModelFolder)
                                             .Where(d => Directory.EnumerateFiles(d, "*.gguf", SearchOption.AllDirectories).Any()));
                    models.AddRange(Directory.GetFiles(LlamaModels.ModelFolder, "*.gguf"));
                    modelCount = models.Count(f => !Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase));
                }
                modelLabel = Lang.T("update.01Models", Rel(LlamaModels.ModelFolder), modelCount);
                break;

            case Tool.ComfyUI:
                kind = "ComfyUI";
                if (Directory.Exists(Paths.ComfyUI))
                {
                    string inner = Path.Combine(Paths.ComfyUI, "ComfyUI");
                    foreach (string e in Directory.EnumerateFileSystemEntries(Paths.ComfyUI))
                        if (!string.Equals(e, inner, StringComparison.OrdinalIgnoreCase)) program.Add(e);
                    if (Directory.Exists(inner))
                        foreach (string e in Directory.EnumerateFileSystemEntries(inner))
                        {
                            string n = Path.GetFileName(e);
                            if (ComfyKeep.Contains(n, StringComparer.OrdinalIgnoreCase)) kept.Add(e);
                            else if (string.Equals(n, ComfyModels, StringComparison.OrdinalIgnoreCase)) models.Add(e);
                            else program.Add(e);
                        }
                }
                if (models.Count > 0)
                {
                    modelCount = SafeFiles(models[0]).Count(f => Path.GetExtension(f).ToLowerInvariant() is ".safetensors" or ".gguf" or ".ckpt" or ".pt" or ".pth" or ".bin" or ".onnx");
                    modelLabel = Lang.T("update.modelFiles", Rel(models[0]), modelCount);
                }
                break;

            case Tool.Ffmpeg:
                Add(program, Path.Combine(ToolsFolder, "ffmpeg"));
                break;

            case Tool.Strata:
                kind = "Strata";
                program.AddRange(StrataProgram());
                string strataData = Path.Combine(Paths.Root, "Data", "Strata");
                if (Directory.Exists(strataData))
                    foreach (string e in Directory.EnumerateFileSystemEntries(strataData))
                        if (!Path.GetFileName(e).Equals("LIESMICH.txt", StringComparison.OrdinalIgnoreCase)) models.Add(e);
                modelCount = models.Count;
                modelLabel = Lang.T("update.0ModelsAndData", Rel(strataData));
                break;

            case Tool.Flm:
                kind = "FastFlowLM";
                if (Flm.Exe is string flmExe)
                    program.Add(OperatingSystem.IsWindows() ? Path.GetDirectoryName(flmExe)! : flmExe);
                if (Directory.Exists(Flm.ModelFolder))
                    models.AddRange(Directory.EnumerateFileSystemEntries(Flm.ModelFolder));
                modelCount = models.Count(Directory.Exists);
                modelLabel = Lang.T("update.01Models", Flm.ModelFolder, modelCount);
                break;

            case Tool.ExLlama:
                kind = "exllamav3";
                Add(program, Paths.TabbyApi);
                if (!SearXng.Present() && !Basalt.Present()) Add(program, Paths.Uv);   // uv samt Python brauchen auch SearXNG und Basalt
                if (Directory.Exists(Paths.Exl3Models))
                    models.AddRange(Directory.GetDirectories(Paths.Exl3Models));
                modelCount = models.Count;
                modelLabel = Lang.T("update.01Models", Rel(Paths.Exl3Models), modelCount);
                break;

            case Tool.SearXng:
                Add(program, SearXng.Folder);
                if (!Setup.TabbyPresent() && !Basalt.Present()) Add(program, Paths.Uv);   // uv samt Python brauchen auch exllamav3 und Basalt
                break;

            case Tool.Basalt:
                kind = Basalt.Kind;
                Add(program, Basalt.Folder);
                if (!Setup.TabbyPresent() && !SearXng.Present()) Add(program, Paths.Uv);
                if (Directory.Exists(Basalt.ModelFolder))
                    models.AddRange(Directory.EnumerateFileSystemEntries(Basalt.ModelFolder));
                modelCount = Basalt.AllFiles().Count;
                modelLabel = Lang.T("update.01Models", Rel(Basalt.ModelFolder), modelCount);
                break;
        }

        var entries = new List<string>();
        try { entries = ConfigFile.Models().Where(m => m.Kind == kind).Select(m => m.Id).ToList(); }
        catch { }
        return new UninstallPlan(w, program, Size(program), models, Size(models), modelCount, modelLabel, entries, kept);
    }

    /// <summary>Strata-Programm: Windows %LOCALAPPDATA%\Strata\terminal, Linux ~/.local/share/strata/terminal und der Link ~/.local/bin/strata.</summary>
    private static List<string> StrataProgram()
    {
        var list = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            string t = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Strata", "terminal");
            if (Directory.Exists(t)) list.Add(t);
        }
        else
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".local", "share");
            string t = Path.Combine(data, "strata", "terminal");
            if (Directory.Exists(t)) list.Add(t);
            string link = Path.Combine(home, ".local", "bin", "strata");
            if (File.Exists(link) || new FileInfo(link).LinkTarget != null) list.Add(link);
        }
        return list;
    }

    /// <summary>Werkzeug entfernen. Vorher entlädt bzw. beendet der Aufrufer, was die Dateien benutzt.</summary>
    public async Task<string?> UninstallAsync(UninstallPlan plan, bool models, bool entries, SwapClient swap)
    {
        if (Running != null) return Lang.T("update.anUpdateIsAlready");
        Running = plan.Tool;
        var errors = new List<string>();
        try
        {
            bool unload = plan.Tool != Tool.SearXng;   // SearXNG hat mit Modellen und llama-swap nichts zu tun
            ProgressInfo = unload ? Lang.T("update.unloadingModels") : Lang.T("update.stoppingSearxng");
            if (unload && SwapClient.ProcessRunning()) await swap.UnloadAsync();
            if (plan.Tool == Tool.Strata) await Task.Run(() => Platform.StopStrata(30000));
            await Task.Delay(2000);   // Prozesse Dateien freigeben lassen

            if (entries && plan.Entries.Count > 0)
            {
                ProgressInfo = Lang.T("update.removingEntriesFromConfig");
                try { ConfigFile.Remove(plan.Entries); }
                catch (Exception ex) { errors.Add("config.yaml: " + ex.Message); }
            }

            // FastFlowLM ist fest installiert: Deinstallationsprogramm von Windows bzw. apt statt Dateien löschen
            if (plan.Tool == Tool.Flm)
            {
                await StopFlmAsync(swap);
                ProgressInfo = OperatingSystem.IsWindows() ? Lang.T("update.removingFastflowlmWindowsWindow") : Lang.T("update.removingFastflowlmTerminalWindow");
                if (await UninstallFlmAsync() is string e) errors.Add(e);
                Flm.Forget();
            }
            var paths = plan.Tool == Tool.Flm ? new List<string>() : new List<string>(plan.Program);
            paths.AddRange(OldVersions(plan.Tool));
            if (models) paths.AddRange(plan.Models);
            ProgressInfo = Lang.T("update.deletingFiles");
            await Task.Run(() =>
            {
                foreach (string p in paths)
                    if (Delete(p) is string e) errors.Add(e);
            });
            if (plan.Tool == Tool.ComfyUI && models) DeleteIfEmpty(Paths.ComfyUI);
            if (plan.Tool == Tool.Strata && OperatingSystem.IsWindows()) RemoveStrataFromPath();

            // llama-swap neu starten: Einträge des entfernten Werkzeugs werden dann ausgeblendet bzw. sind weg
            if (unload && File.Exists(SwapClient.Exe) && SwapClient.ProcessRunning())
            {
                ProgressInfo = Lang.T("update.restartingLlamaSwap");
                await StopAllAsync(swap);
                SwapClient.Launch();
            }
        }
        catch (Exception ex) { errors.Add(ex.Message); }
        finally
        {
            Running = null;
            ProgressInfo = null;
            CheckedAt = DateTime.MinValue;
        }
        return errors.Count == 0 ? null : string.Join("\n", errors.Take(8)) + (errors.Count > 8 ? Lang.T("update.nAnd0More", errors.Count - 8) : "");
    }

    /// <summary>FastFlowLM entfernen: Windows msiexec /x (Administratorrechte), Linux apt remove des Pakets von flm. Fehlertext oder null.</summary>
    private static async Task<string?> UninstallFlmAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            if (Flm.WindowsUninstallEntry() is not (string code, _, _))
                return Lang.T("update.fastflowlmIsNotListed");
            int c = code.StartsWith('{')
                ? await ElevatedAsync("msiexec.exe", $"/x {code} /qb /norestart")
                : -1;
            if (c == -1) return Lang.T("update.pleaseRemoveFastflowlmUnder");
            return c is 0 or 3010 or 1605 ? null
                 : c is 1223 or 1602 ? Lang.T("update.cancelledRemovingNeedsAdministrator")
                 : Lang.T("update.theUninstallerEndedWith", c);
        }
        int r = await Platform.TerminalAsync(
            "exe=$(readlink -f \"$(command -v flm)\")\n" +
            "pkg=$(dpkg -S \"$exe\" 2>/dev/null | cut -d: -f1 | head -n1)\n" +
            Lang.T("update.ifNPkgThen"),
            Lang.T("update.removeFastflowlm"), Paths.Root, Paths.Log("flm-uninstall.log"));
        return r == 0 ? null : Lang.T("update.removingEndedWithCode", r);
    }

    /// <summary>Alte Versionen eines Werkzeugs löschen.</summary>
    public async Task<string?> DeleteOldAsync(Tool w)
    {
        var errors = new List<string>();
        await Task.Run(() =>
        {
            foreach (string p in OldVersions(w))
                if (Delete(p) is string e) errors.Add(e);
        });
        return errors.Count == 0 ? null : string.Join("\n", errors.Take(8));
    }

    /// <summary>
    /// Nach einer Neuinstallation von ComfyUI: Was beim Deinstallieren geblieben ist (Modelle, eigene Knoten, Ausgabe,
    /// Einstellungen), aus dem beiseitegelegten Ordner in die neue Installation übernehmen.
    /// </summary>
    private static void RestoreComfyLeftovers(string? leftover)
    {
        if (leftover == null || !Directory.Exists(leftover)) return;
        string from = Path.Combine(leftover, "ComfyUI"), to = Path.Combine(Paths.ComfyUI, "ComfyUI");
        foreach (string n in ComfyKeep.Append(ComfyModels))
        {
            string source = Path.Combine(from, n), target = Path.Combine(to, n);
            if (!Directory.Exists(source)) continue;
            if (Directory.Exists(target)) Directory.Delete(target, true);   // frisch ausgepackt, nur Vorlagen
            Directory.Move(source, target);
        }
        DeleteIfEmpty(from);
        DeleteIfEmpty(leftover);
    }

    /// <summary>Ist Tools\ComfyUI nur ein Rest einer Deinstallation (kein main.py), wird er nicht zu ComfyUI_alt_…, sondern übernommen.</summary>
    private static bool ComfyIsLeftover() =>
        Directory.Exists(Paths.ComfyUI) && !File.Exists(Path.Combine(Paths.ComfyUI, "ComfyUI", "main.py"));

    // ------------------------------------------------------------------ Hilfen

    /// <summary>Datei oder Ordner löschen; schreibgeschützte Dateien (z. B. aus git) werden vorher freigegeben. Fehlertext oder null.</summary>
    private static string? Delete(string p)
    {
        try
        {
            var link = new FileInfo(p);
            if (link.LinkTarget != null)   // Verknüpfung: nur sie selbst, nie ihr Ziel
            {
                // Windows: Verknüpfung auf einen Ordner (Junction) lässt sich nur als Ordner entfernen
                if (OperatingSystem.IsWindows() && link.Attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(p, false);
                else File.Delete(p);
                return null;
            }
            if (File.Exists(p)) { File.SetAttributes(p, FileAttributes.Normal); File.Delete(p); return null; }
            if (!Directory.Exists(p)) return null;
            try { Directory.Delete(p, true); }
            catch (UnauthorizedAccessException)
            {
                ClearReadOnly(new DirectoryInfo(p));
                Directory.Delete(p, true);
            }
            return null;
        }
        catch (Exception ex) { return $"{Rel(p)}: {ex.Message}"; }
    }

    private static void ClearReadOnly(DirectoryInfo d)
    {
        foreach (FileSystemInfo i in d.EnumerateFileSystemInfos())
        {
            if (i.LinkTarget != null) continue;   // Verknüpfungen nicht verfolgen
            if (i is DirectoryInfo sub) ClearReadOnly(sub);
            else if (i.Attributes.HasFlag(FileAttributes.ReadOnly)) i.Attributes = FileAttributes.Normal;
        }
    }

    private static void DeleteIfEmpty(string folder)
    {
        try { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch { }
    }

    /// <summary>Gesamtgröße (Verknüpfungen werden nicht verfolgt).</summary>
    public static long Size(IEnumerable<string> paths)
    {
        long sum = 0;
        foreach (string p in paths)
        {
            try
            {
                if (File.Exists(p)) sum += new FileInfo(p).Length;
                else if (Directory.Exists(p) && new DirectoryInfo(p).LinkTarget == null)
                    sum += SafeFiles(p).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            }
            catch { }
        }
        return sum;
    }

    private static IEnumerable<string> SafeFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
        });

    /// <summary>Pfad relativ zum Local_AI-Ordner (für Meldungen), sonst unverändert.</summary>
    public static string Rel(string p)
    {
        string r = Path.GetRelativePath(Paths.Root, p);
        return r.StartsWith("..", StringComparison.Ordinal) ? p : r;
    }

    /// <summary>„1,2 GB“ / „350 MB“.</summary>
    public static string SizeText(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB"
        : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0} MB"
        : bytes == 0 ? "0 KB" : $"{Math.Max(1, bytes / 1024)} KB";

    /// <summary>Strata-Eintrag (…\Strata\terminal\current\bin) aus dem Benutzer-PATH nehmen, sonst nichts daran ändern.</summary>
    [SupportedOSPlatform("windows")]
    private static void RemoveStrataFromPath()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey("Environment", true);
            if (key?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string raw) return;
            RegistryValueKind kindOfValue = key.GetValueKind("Path");
            var parts = raw.Split(';').ToList();
            int removed = parts.RemoveAll(e => e.TrimEnd('\\').EndsWith(@"Strata\terminal\current\bin", StringComparison.OrdinalIgnoreCase));
            if (removed > 0) key.SetValue("Path", string.Join(';', parts), kindOfValue);
        }
        catch { }
    }
}
