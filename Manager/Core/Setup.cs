using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Erste Einrichtung und modularer Betrieb: Ordner, config.yaml aus der Vorlage, API-Key, welche Teile installiert sind.
/// Fehlt ein Teil (Strata, ComfyUI, llama.cpp, exllamav3) oder eine Modelldatei bzw. ein Modellordner, startet llama-swap mit config.aktiv.yaml –
/// einer Kopie von config.yaml, in der die betroffenen Modelle "unlisted: true" haben (in keiner Modellliste sichtbar).
/// </summary>
internal static class Setup
{
    /// <summary>Vorlage für config.yaml: Windows config.vorlage.yaml, Linux config.vorlage.linux.yaml (andere Befehle).</summary>
    public static string SwapTemplate => Path.Combine(Path.GetDirectoryName(Paths.SwapConfig)!,
        OperatingSystem.IsWindows() ? "config.vorlage.yaml" : "config.vorlage.linux.yaml");
    public static string SwapActive => Path.Combine(Path.GetDirectoryName(Paths.SwapConfig)!, "config.aktiv.yaml");
    private static string SettingsFile => Path.Combine(Paths.Root, "Data", "manager.json");

    // ------------------------------------------------------------------ Ordner, Konfiguration, Key

    public static void CreateFolders()
    {
        foreach (string d in new[] { "Tools", "Data/Models", "Data/Models/exl3", "Data/Strata", "Data/Images", "Data/Logs", "Data/Downloads/Characters" })
        {
            try { Directory.CreateDirectory(Path.Combine(Paths.Root, d)); } catch { }
        }
    }

    /// <summary>config.yaml aus der Vorlage anlegen, falls sie fehlt. true = neu angelegt.</summary>
    public static bool CreateConfig()
    {
        try
        {
            if (File.Exists(Paths.SwapConfig)) return false;
            if (!File.Exists(SwapTemplate)) { ManagerLog.Write("config.yaml fehlt, Vorlage auch: " + SwapTemplate); return false; }
            File.Copy(SwapTemplate, Paths.SwapConfig);
            ManagerLog.Info("config.yaml aus der Vorlage angelegt");
            return true;
        }
        catch (Exception ex) { ManagerLog.Write("config.yaml nicht angelegt: " + ex.Message); return false; }
    }

    /// <summary>
    /// Fehlt der API-Key (Umgebung LLAMA_SWAP_KEY oder fester Eintrag in config.yaml), wird einer erzeugt und gespeichert
    /// (Windows: Benutzer-Umgebungsvariable, Linux: Data/keys.json, siehe AccessKeys). Gibt den neuen Key zurück, sonst null.
    /// </summary>
    public static string? EnsureKey()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LLAMA_SWAP_KEY"))) return null;
        string? stored = AccessKeys.Read("LLAMA_SWAP_KEY");
        if (stored != null)
        {
            Environment.SetEnvironmentVariable("LLAMA_SWAP_KEY", stored);   // gerade erst gesetzt: auch für diesen Prozess
            return null;
        }
        if (KeyFromConfig() != null) return null;
        string key = "sk-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        AccessKeys.Set("LLAMA_SWAP_KEY", key);   // auch für diesen Prozess: llama-swap und Bild-MCP erben ihn
        return key;
    }

    /// <summary>Erster fester Eintrag unter apiKeys in config.yaml (Verweise wie ${env.…} zählen nicht).</summary>
    public static string? KeyFromConfig()
    {
        try
        {
            if (!File.Exists(Paths.SwapConfig)) return null;
            bool inside = false;
            foreach (string textLine in File.ReadLines(Paths.SwapConfig))
            {
                if (textLine.StartsWith("apiKeys:", StringComparison.Ordinal)) { inside = true; continue; }
                if (!inside) continue;
                Match m = Regex.Match(textLine, "^\\s*-\\s*\"?([^\"\\s]+)\"?");
                if (m.Success) return m.Groups[1].Value.StartsWith("${", StringComparison.Ordinal) ? null : m.Groups[1].Value;
                if (textLine.Length > 0 && !char.IsWhiteSpace(textLine[0]) && !textLine.StartsWith('#')) break;
            }
        }
        catch { }
        return null;
    }

    // ------------------------------------------------------------------ Was ist installiert?

    public static bool ComfyPresent() => File.Exists(Paths.Python) && File.Exists(Path.Combine(Paths.ComfyUI, "ComfyUI", "main.py"));
    public static bool LlamaCppPresent() => File.Exists(Path.Combine(Paths.LlamaCpp, Platform.Exe("llama-server")));
    public static bool StrataPresent() => FindInPath("strata") != null;
    /// <summary>exllamav3: TabbyAPI samt eigener Python-Umgebung.</summary>
    public static bool TabbyPresent() => File.Exists(Paths.TabbyPython) && File.Exists(Path.Combine(Paths.TabbyApi, "main.py"));

    /// <summary>Linux: Ordner für Programme des Benutzers (Strata installiert sich dorthin), fehlt oft im PATH des Desktops.</summary>
    private static string UserBin => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

    /// <summary>Programm im PATH suchen (Prozess, Benutzer und System – auch direkt nach einer Installation).</summary>
    public static string? FindInPath(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).ToList();
            folders.Add(UserBin);
            foreach (string folder in folders)
            {
                try
                {
                    string p = Path.Combine(folder, name);
                    if (File.Exists(p) && (File.GetUnixFileMode(p) & UnixFileMode.UserExecute) != 0) return p;
                }
                catch { }
            }
            return null;
        }
        string path = string.Join(';', Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        foreach (string folder in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (string extension in new[] { ".cmd", ".exe", ".bat" })
            {
                try
                {
                    string p = Path.Combine(Environment.ExpandEnvironmentVariables(folder), name + extension);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        return null;
    }

    /// <summary>PATH dieses Prozesses um neue Einträge (z. B. nach der Strata-Installation) ergänzen; llama-swap erbt ihn.</summary>
    public static void RefreshPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            string current = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";
            if (Directory.Exists(UserBin) && !current.Split(':').Contains(UserBin))
                Environment.SetEnvironmentVariable("PATH", UserBin + ":" + current);
            return;
        }
        var entryList = new List<string>();
        foreach (string? part in new[] { Environment.GetEnvironmentVariable("PATH"),
                     Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
                     Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) })
            foreach (string e in (part ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!entryList.Contains(e, StringComparer.OrdinalIgnoreCase)) entryList.Add(e);
        Environment.SetEnvironmentVariable("PATH", string.Join(';', entryList));
    }

    // ------------------------------------------------------------------ Konfiguration für llama-swap

    /// <summary>
    /// Pfad der Konfiguration, mit der llama-swap startet. Fehlt nichts: config.yaml selbst.
    /// Sonst config.aktiv.yaml mit "unlisted: true" für Modelle, deren Teil oder Modelldatei fehlt.
    /// </summary>
    public static string ActiveConfig(out List<string> hidden)
    {
        hidden = new List<string>();
        string[] lines;
        try { lines = File.ReadAllLines(Paths.SwapConfig); }
        catch { return Paths.SwapConfig; }

        bool strata = StrataPresent(), comfy = ComfyPresent(), llama = LlamaCppPresent(), tabby = TabbyPresent(), flm = Flm.Present(), basalt = Basalt.Present();
        var insert = new SortedDictionary<int, string>();   // Zeilenindex -> eingerückte Zeile "unlisted: true"

        int start = Array.FindIndex(lines, z => z.StartsWith("models:", StringComparison.Ordinal));
        for (int i = start + 1; start >= 0 && i < lines.Length; i++)
        {
            string z = lines[i];
            if (z.Length > 0 && !char.IsWhiteSpace(z[0]) && !z.StartsWith('#')) break;   // nächster Abschnitt (groups: …)
            Match header = Regex.Match(z, "^  ([^\\s#][^:]*):\\s*(#.*)?$");
            if (!header.Success) continue;

            int j = i + 1;
            var block = new StringBuilder();
            while (j < lines.Length && (lines[j].Trim().Length == 0 || Indentation(lines[j]) > 2))
                block.AppendLine(lines[j++]);
            string b = block.ToString();
            string id = header.Groups[1].Value.Trim().Trim('"');

            string? reason = null;
            bool isStrata = b.Contains("strata-serve", StringComparison.OrdinalIgnoreCase) || b.Contains("strata launch", StringComparison.OrdinalIgnoreCase);
            Match preset = Regex.Match(b, Strata.PresetPattern);
            if (!strata && isStrata)
                reason = Lang.T("setup.strataMissing");
            else if (isStrata && preset.Success && Strata.Presets is List<StrataPreset> exists
                     && !exists.Any(p => string.Equals(p.Name, Strata.PresetName(preset), StringComparison.OrdinalIgnoreCase)))
                reason = Lang.T("setup.strataPresetMissing") + Strata.PresetName(preset);
            else if (!comfy && (id == "comfyui_auto" || b.Contains("Tools/ComfyUI", StringComparison.OrdinalIgnoreCase)))
                reason = Lang.T("setup.comfyuiMissing");
            else if (!llama && (b.Contains("${llama}") || b.Contains("llama-server", StringComparison.OrdinalIgnoreCase)))
                reason = Lang.T("setup.llamaCppMissing");
            else if (Flm.IsBlock(b) && !flm)
                reason = Lang.T("setup.fastflowlmMissing");
            else if (Flm.IsBlock(b) && Flm.TagOf(b) is string tag && Flm.Installed is List<string> have
                     && !have.Contains(tag, StringComparer.OrdinalIgnoreCase))
                reason = Lang.T("setup.fastflowlmModelMissing") + tag;
            else if (Basalt.IsBlock(b) && !basalt)
                reason = Lang.T("setup.basaltMissing");
            else if (Basalt.IsBlock(b) && Basalt.FileOf(b) is string pack && !File.Exists(Basalt.Full(pack)))
                reason = Lang.T("setup.modelFileMissing") + Path.GetFileName(pack);
            else if (ExLlama.IsBlock(b) && !tabby)
                reason = Lang.T("setup.exllamav3Missing");
            else if (ExLlama.IsBlock(b) && ExLlama.Folder(b) is string folder && !File.Exists(Path.Combine(Paths.Exl3Models, folder, "config.json")))
                reason = Lang.T("setup.modelFolderMissing") + folder;
            else
                foreach (string path in LlamaModels.GgufPaths(b))   // Modell, mmproj und LoRA: ohne eine davon startet llama-server nicht
                {
                    string p = LlamaSettings.Resolve(path);
                    if (!File.Exists(p)) { reason = Lang.T("setup.modelFileMissing") + Path.GetFileName(p); break; }
                }

            if (reason != null && !Regex.IsMatch(b, "(?m)^\\s+unlisted:\\s*true"))
            {
                int inner = lines.Skip(i + 1).Take(j - i - 1).Where(x => x.Trim().Length > 0).Select(Indentation).DefaultIfEmpty(4).First();
                insert[i] = new string(' ', inner) + "unlisted: true   # vom Local AI Manager: " + reason;
                hidden.Add($"{id} ({reason})");
            }
            i = j - 1;
        }

        try
        {
            var body = new List<string>();
            for (int i = 0; i < lines.Length; i++)
            {
                body.Add(lines[i]);
                if (insert.TryGetValue(i, out string? extra)) body.Add(extra);
            }
            try { body = GpuRouter.Apply(body); }
            catch (Exception ex) { ManagerLog.Write("Kapazitäts-Router nicht eingetragen: " + ex.Message); }   // dann wie bisher mit groups
            if (insert.Count == 0 && !GpuRouter.Active)
            {
                if (File.Exists(SwapActive)) File.Delete(SwapActive);
                return Paths.SwapConfig;
            }
            var header = new List<string> { "# AUTOMATISCH ERZEUGT vom Local AI Manager - nicht bearbeiten, Änderungen in config.yaml machen." };
            if (insert.Count > 0) header.Add("# Ausgeblendet, weil ein Teil oder eine Modelldatei fehlt: " + string.Join(", ", hidden));
            if (GpuRouter.Active) header.Add("# Gruppen durch den Kapazitäts-Router ersetzt (mehrere Modelle zugleich im Grafikspeicher), siehe GpuRouter.cs.");
            File.WriteAllLines(SwapActive, header.Concat(body), new UTF8Encoding(false));
            return SwapActive;
        }
        catch { return Paths.SwapConfig; }
    }

    private static int Indentation(string z) => z.Length - z.TrimStart(' ').Length;

    // ------------------------------------------------------------------ Einstellungen dieses PCs (Data\manager.json)

    /// <summary>Optionale Teile, die der Startdialog nicht mehr anbieten soll.</summary>
    public static HashSet<string> DontAsk
    {
        get
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (LoadSettings()["dont_ask"] is JsonArray a)
                foreach (JsonNode? n in a) if (n?.GetValueKind() == JsonValueKind.String) set.Add(n.GetValue<string>());
            return set;
        }
        set
        {
            JsonObject o = LoadSettings();
            o["dont_ask"] = new JsonArray(value.OrderBy(x => x).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            SaveSettings(o);
        }
    }

    /// <summary>Einzelne Einstellung (Text) aus Data\manager.json, z. B. llama_backend; null = nicht gesetzt.</summary>
    public static string? Setting(string key) =>
        LoadSettings()[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    /// <summary>Einstellung setzen; null entfernt sie. Andere Einträge bleiben erhalten.</summary>
    public static void SetSetting(string key, string? value)
    {
        JsonObject o = LoadSettings();
        if (value == null) o.Remove(key);
        else o[key] = value;
        SaveSettings(o);
    }

    private static JsonObject LoadSettings()
    {
        try { return JsonNode.Parse(File.ReadAllText(SettingsFile)) as JsonObject ?? new JsonObject(); }
        catch { return new JsonObject(); }
    }

    private static void SaveSettings(JsonObject o)
    {
        try
        {
            KeepDamagedSettings();
            // erst daneben schreiben, dann tauschen: ein Absturz beim Schreiben lässt die alte Datei heil
            string tmp = SettingsFile + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
            File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, SettingsFile, true);
        }
        catch (Exception ex) { ManagerLog.Write("manager.json nicht gespeichert: " + ex.Message); }
    }

    /// <summary>
    /// Unlesbare manager.json vor dem Überschreiben als manager.json.defekt aufheben und melden, statt ihre Einstellungen
    /// still zu verlieren. Ist die Datei nur gesperrt, wirft das Lesen – dann wird nichts überschrieben.
    /// </summary>
    private static void KeepDamagedSettings()
    {
        if (!File.Exists(SettingsFile)) return;
        string text = File.ReadAllText(SettingsFile);
        try { if (JsonNode.Parse(text) is JsonObject) return; }
        catch (JsonException) { }
        File.Copy(SettingsFile, SettingsFile + ".defekt", true);
        ManagerLog.Write("manager.json war beschädigt – alter Inhalt in manager.json.defekt, Einstellungen beginnen neu");
    }
}
