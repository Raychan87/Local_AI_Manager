using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

internal sealed record StrataPreset(string Name, string? Family, string? Model, int? Context, string? Images)
{
    // Weitere Angaben aus "strata launch --list-presets" für die Anzeige im Manager (null = Strata-Standard)
    public string? Drafting { get; init; }
    public string? KvCache { get; init; }
    public int? Port { get; init; }
    /// <summary>Gespeicherte Optimierung („strata tune“): ID und Datum; null = nicht optimiert.</summary>
    public string? TunedPreset { get; init; }
    public string? TunedAt { get; init; }
    /// <summary>Art der Optimierung beim Einrichten (quick/thorough).</summary>
    public string? Tune { get; init; }
    public string? LastUsed { get; init; }
    public string? Created { get; init; }
}

/// <summary>
/// Strata-Modelle: Launcher öffnen (dort Modell einrichten, laden, als Preset speichern) und neue Presets
/// automatisch als Modell in config.yaml übernehmen – in einen markierten Abschnitt am Ende von "models:",
/// dazu in die GPU-Gruppe. Bestehende Einträge werden nie verändert; vorher entsteht config.yaml.bak-&lt;Zeit&gt;.
/// </summary>
internal static class Strata
{
    public const string Marker = "  # --- vom Local AI Manager hinzugefügt (Strata-Presets) – darf angepasst werden ---";

    /// <summary>"-Preset Name" oder "-Preset \"Name mit Leerzeichen\"" im cmd eines Modells.</summary>
    public const string PresetPattern = @"-Preset\s+(?:""([^""]+)""|([^\s""]+))";
    public static string PresetName(Match m) => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;

    /// <summary>Zuletzt gelesene Presets (null = noch nicht gelesen oder Strata fehlt).</summary>
    public static List<StrataPreset>? Presets { get; private set; }

    /// <summary>Presets über "strata launch --list-presets --output json" lesen.</summary>
    public static async Task<List<StrataPreset>?> ReadAsync()
    {
        if (!Setup.StrataPresent()) { Presets = null; return null; }
        try
        {
            ProcessStartInfo psi = Platform.Shell("strata launch --list-presets --output json");
            psi.RedirectStandardOutput = psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            using Process p = Process.Start(psi) ?? throw new Exception(Lang.T("models.strataDoesNotStart"));
            Task<string> disabled = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(30000);
            await p.WaitForExitAsync(cts.Token);
            string text = await disabled;
            int start = text.IndexOf('{');
            if (start < 0) return Presets;
            using JsonDocument doc = JsonDocument.Parse(text[start..]);
            var list = new List<StrataPreset>();
            if (Json.Field(doc.RootElement, "presets") is JsonElement arr && arr.ValueKind == JsonValueKind.Array)
                foreach (JsonElement e in arr.EnumerateArray())
                {
                    string? name = Json.Text(e, "name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    double? k = Json.Number(e, "context");
                    double? port = Json.Number(e, "port");
                    list.Add(new StrataPreset(name, Json.Text(e, "family"), Json.Text(e, "model"), k is double d ? (int)d : null, Json.Text(e, "vision"))
                    {
                        Drafting = Json.Text(e, "drafting"), KvCache = Json.Text(e, "kv"), Port = port is double pd ? (int)pd : null,
                        TunedPreset = Json.Text(e, "tuned_preset"), TunedAt = Json.Text(e, "tuned_at"), Tune = Json.Text(e, "tune"),
                        LastUsed = Json.Text(e, "last_used"), Created = Json.Text(e, "created"),
                    });
                }
            Presets = list;
            return list;
        }
        catch { return Presets; }
    }

    /// <summary>Preset in Strata löschen (Modelldateien bleiben). true = danach wirklich weg.</summary>
    public static async Task<bool> DeletePresetAsync(string name)
    {
        ProcessStartInfo psi = Platform.Shell($"strata launch --delete-preset \"{name}\" --yes");
        psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        using Process p = Process.Start(psi) ?? throw new Exception(Lang.T("models.strataDoesNotStart"));
        _ = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(30000);
        await p.WaitForExitAsync(cts.Token);
        List<StrataPreset>? after = await ReadAsync();
        return after != null && !after.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Strata-Launcher (geführte Bildschirme) im Konsolen- bzw. Terminalfenster öffnen und warten, bis er geschlossen wird.</summary>
    public static async Task LauncherAsync()
    {
        await Platform.TerminalAsync("strata launch", Lang.T("models.strataLauncher"), Paths.Root, Paths.Log("strata-launcher.log"));
    }

    /// <summary>Gespeichertes Preset zu einem Namen (aus der zuletzt gelesenen Liste); null = unbekannt.</summary>
    public static StrataPreset? Find(string? name) =>
        name == null ? null : Presets?.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Preset optimieren: "strata tune auto" misst die aktuellen Einstellungen, probiert einzelne Änderungen und speichert
    /// die schnellste als Optimierung des Presets (gilt bei jedem Start). Läuft sichtbar im Konsolenfenster;
    /// quick ≈ 20 Minuten, thorough bis 2 Stunden. Das Modell darf dabei nicht laufen. Danach die Presets neu lesen.
    /// </summary>
    public static async Task TuneAsync(string preset, bool thorough)
    {
        string mode = thorough ? "thorough" : "quick";
        // Windows: Fenster bleibt am Ende offen (pause), damit das Ergebnis lesbar ist
        string command = OperatingSystem.IsWindows()
            ? Lang.T("models.callStrataTuneAuto", preset, mode)
            : Lang.T("models.strataTuneAuto0", preset, mode);
        await Platform.TerminalAsync(command, Lang.T("models.optimizeStrata"), Paths.Root, Paths.Log("strata-tune.log"));
        await ReadAsync();
    }

    /// <summary>Befehl, mit dem llama-swap ein Strata-Preset startet (Windows: PowerShell-Skript, Linux: Shell-Skript).</summary>
    public static string ServeCommand(string preset, string context) => OperatingSystem.IsWindows()
        ? $"powershell -NoProfile -ExecutionPolicy Bypass -File Config/Strata/strata-serve.ps1 -Port ${{PORT}} -Preset \"{preset}\" -Context {context} -Set none"
        : $"/bin/sh Config/Strata/strata-serve.sh -Port ${{PORT}} -Preset \"{preset}\" -Context {context} -Set none";

    /// <summary>
    /// Pfad, an dem llama-swap prüft, ob Strata bereit ist. Neuere Strata-Versionen (Linux, 0.2.28) verlangen für /v1/models den
    /// API-Key und antworten ohne ihn mit 401 – llama-swap wartet dann vergeblich. /health antwortet ohne Key.
    /// Windows bleibt bei /v1/models (dort so erprobt).
    /// </summary>
    public static string HealthEndpoint => OperatingSystem.IsWindows() ? "/v1/models" : "/health";

    /// <summary>
    /// Linux: vorhandene Strata-Einträge in config.yaml von „checkEndpoint: /v1/models“ auf /health umstellen.
    /// Gibt die geänderten Modell-IDs zurück (leer = nichts geändert).
    /// </summary>
    public static List<string> FixHealthCheck()
    {
        var changedIds = new List<string>();
        string file = Paths.SwapConfig;
        if (OperatingSystem.IsWindows() || !File.Exists(file)) return changedIds;
        List<string> lines = File.ReadAllLines(file).ToList();
        // Modell-Blöcke beginnen mit "  id:" (zwei Leerzeichen); darin cmd mit strata-serve.sh und die alte Prüfadresse
        int start = -1;
        bool modified = false;
        void Check(int end)
        {
            if (start < 0) return;
            var block = Enumerable.Range(start, end - start);
            if (!block.Any(i => lines[i].Contains("strata-serve.sh"))) return;
            foreach (int i in block)
                if (lines[i].Trim() == "checkEndpoint: /v1/models")
                {
                    lines[i] = lines[i].Replace("/v1/models", HealthEndpoint);
                    changedIds.Add(lines[start].Trim().Split(':')[0]);
                    modified = true;
                }
        }
        for (int i = 0; i < lines.Count; i++)
        {
            string l = lines[i];
            bool modelStart = l.StartsWith("  ") && !l.StartsWith("   ") && l.TrimEnd().Contains(':') && !l.TrimStart().StartsWith('#');
            bool topLevel = l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.StartsWith('#');
            if (modelStart || topLevel)
            {
                Check(i);
                start = modelStart ? i : -1;
            }
        }
        Check(lines.Count);
        if (modified) File.WriteAllLines(file, lines);
        return changedIds;
    }

    /// <summary>
    /// Eintrag für ein Preset mit den Standardwerten (wie beim Übernehmen): Name „[Strata] Preset“, Kontext aus dem Preset,
    /// bleibt geladen, Bild laut Preset. header = vorhandene Kopfzeile (beim Zurücksetzen), sonst eine neue.
    /// </summary>
    public static List<string> NewBlock(string id, StrataPreset p, string? header = null)
    {
        string description = string.Join(" ", new[] { p.Family, p.Model }.Where(x => !string.IsNullOrWhiteSpace(x)));
        string context = p.Context is int k && k > 0 ? (k % 1024 == 0 ? $"{k / 1024}k" : k.ToString()) : "preset";
        var b = new List<string>
        {
            header ?? $"  {id}:   # Strata-Preset {p.Name}" + (description.Length > 0 ? $" ({description})" : "") + $", übernommen am {DateTime.Now:dd.MM.yyyy}",
            "    name: " + LlamaSettings.YamlText(ModelBlock.WithPrefix("Strata", p.Name)),
            $"    cmd: {ServeCommand(p.Name, context)}",
            "    cmdStop: strata launch --stop",
            "    proxy: http://127.0.0.1:${PORT}",
            "    checkEndpoint: " + HealthEndpoint,
            "    ttl: 0                # bleibt geladen, bis etwas anderes die GPU braucht",
        };
        // Bildverständnis (vision on/cpu/gpu) für den Local AI Chat kenntlich machen
        if (p.Images is string v && v != "off") b.AddRange(new[] { "    metadata:", "      vision: true" });
        return b;
    }

    /// <summary>
    /// Neue Presets (in config.yaml noch nirgends mit "-Preset &lt;Name&gt;" genutzt) als Modelle eintragen.
    /// Gibt die neuen Modell-IDs zurück (leer = nichts geändert).
    /// </summary>
    public static List<string> Apply(IReadOnlyList<StrataPreset> presets)
    {
        var updated = new List<string>();
        string file = Paths.SwapConfig;
        if (!File.Exists(file) || presets.Count == 0) return updated;
        string[] lines = File.ReadAllLines(file);

        var used = Regex.Matches(string.Join("\n", lines), PresetPattern).Select(PresetName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> ids = ConfigFile.ModelIds(lines);
        var missingList = presets.Where(p => !used.Contains(p.Name)).ToList();
        if (missingList.Count == 0) return updated;

        var blocks = new List<(string, List<string>)>();
        foreach (StrataPreset p in missingList)
        {
            string id = ConfigFile.FreeId("strata-" + p.Name, ids);
            ids.Add(id);
            blocks.Add((id, NewBlock(id, p)));
            updated.Add(id);
        }
        // GPU-Gruppe: löst andere GPU-Modelle ab statt daneben zu laden
        ConfigFile.Insert(Marker, blocks, "gpu");
        return updated;
    }
}

/// <summary>
/// Phase eines ladenden Strata-Modells aus seinem Protokoll Data/Logs/strata-serve-&lt;Preset&gt;.log (schreiben
/// strata-serve.ps1/.sh). Nach Updates lädt Strata erst Teile nach und misst die schnellste Einstellung („Tuning“,
/// GPU voll ausgelastet) – das dauert Minuten; ohne diese Anzeige stünde dort nur „lädt …“.
/// </summary>
internal static class StrataPhase
{
    private static readonly object gate = new();
    private static readonly Dictionary<string, (DateTime Read, string? Phase)> cache = new();

    /// <summary>Text wie „tunt (Runde 1 von 2) …“ oder „lädt Update 41 % …“; null = keine besondere Phase erkannt.</summary>
    public static string? Of(string? cmd)
    {
        if (cmd == null || !cmd.Contains("strata-serve", StringComparison.OrdinalIgnoreCase)) return null;
        Match m = Regex.Match(cmd, Strata.PresetPattern);
        if (!m.Success) return null;
        string file = Paths.Log($"strata-serve-{(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)}.log");
        lock (gate)
        {
            // höchstens einmal je Sekunde lesen (die Anzeige fragt bei jedem Neuzeichnen)
            if (cache.TryGetValue(file, out var c) && DateTime.Now - c.Read < TimeSpan.FromSeconds(1)) return c.Phase;
            string? phase = Read(file);
            cache[file] = (DateTime.Now, phase);
            return phase;
        }
    }

    private static string? Read(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            // nur das Ende der Datei (die Protokolle werden fortgeschrieben)
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Max(0, fs.Length - 16384), SeekOrigin.Begin);
            string text = new StreamReader(fs).ReadToEnd();
            int start = text.LastIndexOf("===== Start:", StringComparison.Ordinal);
            if (start >= 0) text = text[start..];
            string preset = Regex.Match(text, @"===== Start:.*?Preset (.+?), Kontext") is { Success: true } pm ? pm.Groups[1].Value : "";
            string[] lines = text.Split('\n');
            // von hinten: die letzte aussagekräftige Zeile entscheidet
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string l = lines[i].Trim();
                if (l.Length == 0) continue;
                if (Line(l, preset) is string phase) return phase;
                if (l.Contains("laeuft auf Port") || l.Contains("läuft auf Port")
                    || Regex.IsMatch(l, @"\b(loading|starting|serving|listening|ready)\b", RegexOptions.IgnoreCase))
                    return null;   // Update/Tuning vorbei: normales Laden
            }
        }
        catch { }
        return null;
    }

    /// <summary>Text zu einer Zeile von „strata launch“; null = keine besondere Phase (Engine-Update, Tuning, Download).</summary>
    private static string? Line(string l, string preset)
    {
        // Engine-Update: Download (mit %), Entpacken, Probestart
        if (Regex.Match(l, @"^Downloading the engine\b.*?(\d+)\s*%") is { Success: true } dl) return Lang.T("status.strataEngineDownload", dl.Groups[1].Value);
        if (l.StartsWith("Downloading the engine", StringComparison.Ordinal)) return Lang.T("status.strataEngineDownload", "0");
        if (l.StartsWith("Unpacking ", StringComparison.Ordinal)) return Lang.T("status.strataEngineUnpack");
        if (l.StartsWith("Test-starting the engine", StringComparison.Ordinal)) return Lang.T("status.strataEngineTest");
        if (l.StartsWith("Checking the engine", StringComparison.Ordinal)) return Lang.T("status.strataEngineCheck");
        // Modelldateien laden (erster Start oder fehlende Teile)
        if (l.StartsWith("Getting ", StringComparison.Ordinal) && l.Contains(" ready", StringComparison.Ordinal)) return Lang.T("status.strataModelFiles");
        // Tuning: Fortschritt aus <preset>.tune.json, sonst aus der Zeile
        if (l.StartsWith("Tuning for the best speed", StringComparison.Ordinal) || l.StartsWith("Measuring your current settings", StringComparison.Ordinal)
            || l.StartsWith("Trying", StringComparison.Ordinal))
        {
            if (TuneProgress(preset) is string runs) return runs;
            Match r = Regex.Match(l, @"\(round (\d+) of (\d+)\)");
            return r.Success ? Lang.T("models.tuningRound0Of", r.Groups[1].Value, r.Groups[2].Value) : Lang.T("status.tuning");
        }
        // Draft-Schicht nachladen bzw. einrichten
        if (Regex.Match(l, @"^MTP draft layer:.*\((\d+)%\)") is { Success: true } d) return Lang.T("models.loadingUpdate0", d.Groups[1].Value);
        if (l.StartsWith("Updating the draft layer", StringComparison.Ordinal) || l.StartsWith("fetching", StringComparison.Ordinal)
            || l.StartsWith("Download source", StringComparison.Ordinal))
            return Lang.T("models.loadingUpdate");
        if (l.StartsWith("Preparing the draft layer", StringComparison.Ordinal) || l.StartsWith("packing the draft layer", StringComparison.Ordinal)
            || l.StartsWith("making the draft layer", StringComparison.Ordinal) || l.StartsWith("wrote ", StringComparison.Ordinal))
            return Lang.T("models.settingUpUpdate");
        return null;
    }

    /// <summary>
    /// Fortschritt des Tunings aus Strata/launch/&lt;preset&gt;.tune.json (runs_done, runs_planned, minutes_left) – nur, wenn die
    /// Datei gerade geschrieben wird (jünger als 2 Minuten).
    /// </summary>
    private static string? TuneProgress(string preset)
    {
        if (preset.Length == 0) return null;
        string f = Path.Combine(LaunchFolder, Slug(preset) + ".tune.json");
        if (!File.Exists(f) || DateTime.Now - File.GetLastWriteTime(f) > TimeSpan.FromMinutes(2)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(f));
            JsonElement root = doc.RootElement;
            if (Json.Number(root, "runs_done") is not double done || Json.Number(root, "runs_planned") is not double planned || planned <= 0) return null;
            int run = (int)Math.Min(done + 1, planned);
            return Json.Number(root, "minutes_left") is double left && left > 0
                ? Lang.T("status.strataTuneRunsLeft", run, (int)planned, (int)Math.Ceiling(left))
                : Lang.T("models.tuningRound0Of", run, (int)planned);
        }
        catch { return null; }
    }

    /// <summary>Strata-Ordner für Startdaten: Windows %LOCALAPPDATA%\Strata\launch, Linux $XDG_STATE_HOME/strata/launch.</summary>
    private static string LaunchFolder => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Strata", "launch")
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } x ? x
                       : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"), "strata", "launch");

    /// <summary>Dateiname eines Presets wie bei Strata (settings.slug): klein, a-z0-9_-, beginnt mit Buchstabe, höchstens 48 Zeichen.</summary>
    private static string Slug(string name)
    {
        string t = Regex.Replace(Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9_-]+", "-"), "-{2,}", "-").Trim('-', '_');
        if (t.Length == 0) t = "launch";
        if (!char.IsLetter(t[0])) t = "l" + t;
        return t.Length > 48 ? t[..48] : t;
    }
}
