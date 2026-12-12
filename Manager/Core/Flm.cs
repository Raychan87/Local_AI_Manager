using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Local_AI_Manager;

/// <summary>
/// FastFlowLM: Sprachmodelle auf der NPU von AMD Ryzen AI (XDNA2) und – Backend oga-hipep, nur Windows – auf der Radeon-GPU.
/// Das Programm „flm“ wird fest installiert (Windows: flm-setup.msi von GitHub, Linux: .deb und NPU-Treiber per apt).
/// Modelle lädt man im Modellfenster, Reiter „FastFlowLM“ („flm pull“, Flm.Catalog.cs); geladene Modelle übernimmt der Manager
/// wie Strata-Presets automatisch als Einträge in config.yaml: je Modell ein eigenes „flm serve &lt;tag&gt; --port ${PORT}“.
/// NPU-Modelle stehen in der Gruppe npu (bleiben neben einem GPU-Modell geladen), GPU-Modelle in der Gruppe gpu
/// (teilen sich die Grafik mit llama.cpp und ComfyUI). So laufen ein NPU- und ein GPU-Modell als zwei Prozesse nebeneinander
/// (Entscheidung des Nutzers 08.12.2026 statt „flm serve --max-loaded-models 2“: Name, Kontext und Bild je Modell bleiben).
/// </summary>
internal static partial class Flm
{
    // Markierung bleibt wörtlich (der Manager findet daran seinen Abschnitt in vorhandenen config.yaml)
    public const string Marker = "  # --- vom Local AI Manager hinzugefügt (FastFlowLM, NPU) – darf angepasst werden ---";
    public const string Group = "npu";
    public const string GpuGroup = "gpu";

    /// <summary>
    /// Läuft das Modell auf der GPU? Laut FastFlowLM-Doku (docs/instructions/cli.md, „Choose an Execution Backend“): Backend
    /// oga-hipep = GPU, flm und core = NPU; ohne Angabe aus dem Katalog gilt der Tag – Familie auf „-oga-hipep“ = GPU.
    /// </summary>
    public static bool IsGpu(string? tag, string? backend = null)
    {
        backend ??= tag == null ? null : Find(tag)?.Backend;
        if (backend != null) return backend.Equals("oga-hipep", StringComparison.OrdinalIgnoreCase);
        return tag != null && tag.Split(':')[0].EndsWith("-oga-hipep", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>„NPU“ oder „GPU“.</summary>
    public static string Device(string? tag) => IsGpu(tag) ? "GPU" : "NPU";

    /// <summary>Gruppe in config.yaml: npu bzw. gpu.</summary>
    public static string GroupFor(string? tag) => IsGpu(tag) ? GpuGroup : Group;

    /// <summary>Art für den Namensvorsatz (<see cref="ModelBlock.Prefix"/>): „[FLM-NPU] “ bzw. „[FLM-GPU] “.</summary>
    public static string PrefixKind(string? tag) => IsGpu(tag) ? "FastFlowLM-GPU" : "FastFlowLM";
    public const string Repo = "ROCm/FastFlowLM";

    /// <summary>„flm serve tag“ bzw. „…/flm.exe" serve tag“ im cmd eines Modells; Gruppe 1 = Modell-Tag.</summary>
    public const string ServePattern = @"\bflm(?:\.exe)?""?\s+serve\s+""?([^\s""]+)";

    /// <summary>Zuletzt gelesene geladene Modelle (null = noch nicht gelesen oder FastFlowLM fehlt).</summary>
    public static List<string>? Installed { get; private set; }

    public static bool IsBlock(string block) => Regex.IsMatch(block, ServePattern);

    public static string? TagOf(string block) => Regex.Match(block, ServePattern) is { Success: true } m ? m.Groups[1].Value : null;

    // ------------------------------------------------------------------ Programm finden

    private static (DateTime At, string? Path) found = (DateTime.MinValue, null);

    /// <summary>Pfad von flm bzw. flm.exe oder null. Wird 10 Sekunden gemerkt (das Statusfenster fragt alle 1,5 s).</summary>
    public static string? Exe
    {
        get
        {
            if (DateTime.Now - found.At < TimeSpan.FromSeconds(10)) return found.Path;
            string? p = Search();
            found = (DateTime.Now, p);
            return p;
        }
    }

    /// <summary>Nach einer Installation oder Deinstallation neu suchen.</summary>
    public static void Forget() => found = (DateTime.MinValue, null);

    private static string? Search()
    {
        {
            if (Setup.FindInPath("flm") is string p && !p.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                return p;
            var candidates = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                candidates.Add(Path.Combine(pf, "flm", "flm.exe"));
                candidates.Add(Path.Combine(pf, "FastFlowLM", "flm.exe"));
                if (WindowsUninstallEntry() is { Location: string loc })
                {
                    candidates.Add(Path.Combine(loc, "flm.exe"));
                    candidates.Add(Path.Combine(loc, "bin", "flm.exe"));
                }
            }
            else candidates.AddRange(new[] { "/opt/fastflowlm/bin/flm", "/usr/local/bin/flm", "/usr/bin/flm" });
            return candidates.FirstOrDefault(File.Exists);
        }
    }

    public static bool Present() => Exe != null;

    /// <summary>
    /// Befehl für llama-swap: „flm“, wenn es im PATH liegt (llama-swap erbt den PATH des Managers), sonst der volle Pfad
    /// mit Schrägstrichen in Anführungszeichen (Leerzeichen in „Program Files“).
    /// </summary>
    private static string CommandName()
    {
        string? inPath = Setup.FindInPath("flm");
        if (inPath != null && Path.GetExtension(inPath).Equals(OperatingSystem.IsWindows() ? ".exe" : "", StringComparison.OrdinalIgnoreCase)) return "flm";
        return Exe is string e ? "\"" + e.Replace('\\', '/') + "\"" : "flm";
    }

    /// <summary>
    /// Grundordner von FastFlowLM: FLM_MODEL_PATH, sonst Windows %USERPROFILE%\.flm, Linux ~/.config/flm.
    /// Laut Quellcode (src/common/utils.cpp get_models_directory, src/create_new_model.md) ist FLM_MODEL_PATH der
    /// Ordner ÜBER models\ – die Modelle liegen in &lt;Grundordner&gt;\models\&lt;Modell&gt;\, daneben z. B. history\.
    /// </summary>
    public static string BaseFolder
    {
        get
        {
            if (Environment.GetEnvironmentVariable("FLM_MODEL_PATH") is { Length: > 0 } env) return env;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return OperatingSystem.IsWindows() ? Path.Combine(home, ".flm") : Path.Combine(home, ".config", "flm");
        }
    }

    /// <summary>Ordner der Modelle: &lt;Grundordner&gt;\models.</summary>
    public static string ModelFolder => Path.Combine(BaseFolder, "models");

    /// <summary>
    /// Ordner eines Modells: &lt;Modellordner&gt;\&lt;name aus dem Katalog&gt; (so baut FastFlowLM den Pfad, model_list.hpp get_model_path).
    /// Dort liegen tokenizer_config.json, chat_template.jinja und ggf. generation_config.json. null = Name unbekannt oder Ordner fehlt.
    /// </summary>
    public static string? FolderOf(string? tag) =>
        Find(tag)?.Name is string n && Path.Combine(ModelFolder, n) is string dir && Directory.Exists(dir) ? dir : null;

    /// <summary>Hugging-Face-Repo eines Modells („FastFlowLM/Qwen3-8B-NPU2“) aus der Katalog-URL, null = unbekannt.</summary>
    public static string? RepoOf(string? tag) =>
        Find(tag)?.Url is string u && Regex.Match(u, @"huggingface\.co/([^/]+/[^/?#]+)") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>Werte für reasoning_effort, die FastFlowLM annimmt (andere → HTTP 400); no_think nur bei Hy-Memory.</summary>
    private static readonly string[] EffortLevels = { "none", "minimal", "low", "medium", "high", "xhigh", "max", "no_think" };

    /// <summary>
    /// Denkmodus eines FastFlowLM-Modells: Chat-Vorlage im Modellordner, nur Stufen, die FastFlowLM annimmt („off“ heißt dort „none“).
    /// Ohne Vorlage (Modell nicht geladen) gilt die Katalogangabe „Denken“; FromCatalog = true.
    /// </summary>
    public static (ThinkingInfo Info, bool FromCatalog) Thinking(string? tag)
    {
        ThinkingInfo t = ChatTemplate.Analyze(ChatTemplate.FromFolder(FolderOf(tag)));
        if (!t.Known)
            return Find(tag) is FlmModel f ? (new ThinkingInfo(Array.Empty<string>(), null, f.Think, f.Think, true), true) : (t, false);
        var levels = t.Levels.Select(l => l == "off" ? "none" : l).Where(l => EffortLevels.Contains(l)).Distinct().ToList();
        string? def = t.Default == "off" ? "none" : t.Default;
        return (t with { Levels = levels, Default = def != null && levels.Contains(def) ? def : null }, false);
    }

    // ------------------------------------------------------------------ Modellordner unter Data\

    /// <summary>Gewünschter Grundordner (Wert von FLM_MODEL_PATH): Data/Models/flm im Local_AI-Ordner.</summary>
    public static string WantedBaseFolder => Path.Combine(Paths.Root, "Data", "Models", "flm");

    /// <summary>Gewünschter Modellordner: Data/Models/flm/models (FastFlowLM hängt models selbst an).</summary>
    public static string WantedModelFolder => Path.Combine(WantedBaseFolder, "models");

    /// <summary>
    /// Frühere Versionen haben die Modelle direkt nach Data\Models\flm\&lt;Modell&gt;\ verschoben (FLM_MODEL_PATH falsch als
    /// Modellordner verstanden) – dort findet FastFlowLM sie nicht. Solche Ordner (erkennbar an config.json) nach
    /// Data\Models\flm\models\ verschieben. Gibt die Zahl der verschobenen Ordner zurück.
    /// </summary>
    public static int MoveMisplacedModels()
    {
        string root = WantedBaseFolder, models = WantedModelFolder;
        if (!Directory.Exists(root)) return 0;
        int moved = 0;
        foreach (string dir in Directory.GetDirectories(root))
        {
            string name = Path.GetFileName(dir);
            if (name.Equals("models", StringComparison.OrdinalIgnoreCase) || name.Equals("history", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(Path.Combine(dir, "config.json"))) continue;
            string target = Path.Combine(models, name);
            if (Path.Exists(target)) continue;
            Directory.CreateDirectory(models);
            Directory.Move(dir, target);   // gleiches Laufwerk: nur Umbenennen
            moved++;
        }
        return moved;
    }

    /// <summary>Läuft gerade ein flm (z. B. „flm serve“ unter llama-swap)? Dann wird nichts verschoben.</summary>
    public static bool Running => System.Diagnostics.Process.GetProcessesByName("flm").Length > 0;

    public static bool SamePath(string? a, string? b) =>
        a != null && b != null && string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
                                                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// FLM_MODEL_PATH auf <see cref="WantedBaseFolder"/> setzen (Modelle dann in <see cref="WantedModelFolder"/>): Windows dauerhaft als Benutzervariable (gilt auch für ein
    /// selbst gestartetes flm), immer auch für diesen Prozess – llama-swap und flm erben sie beim nächsten Start.
    /// Laut FastFlowLM-Doku (fastflowlm.com/docs/instructions/cli) wird die Variable beim Start von flm gelesen.
    /// </summary>
    public static void UseWantedModelFolder()
    {
        Directory.CreateDirectory(WantedModelFolder);
        string folder = WantedBaseFolder;
        if (OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("FLM_MODEL_PATH", folder, EnvironmentVariableTarget.User);
        Environment.SetEnvironmentVariable("FLM_MODEL_PATH", folder);
    }

    /// <summary>Belegter Platz im Ordner in Bytes (0, wenn er fehlt).</summary>
    public static long FolderSize(string folder)
    {
        try
        {
            return Directory.Exists(folder)
                ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Inhalt des alten Modellordners in den neuen verschieben: auf demselben Laufwerk sofort, sonst kopieren und danach
    /// löschen. Schon vorhandene Einträge im Ziel bleiben unberührt (die alten bleiben dann liegen). Gibt die Zahl der
    /// übersprungenen Einträge zurück.
    /// </summary>
    public static Task<int> MoveModelsAsync(string from, string to, IProgress<string> progress) => Task.Run(() =>
    {
        Directory.CreateDirectory(to);
        bool sameDrive = string.Equals(Path.GetPathRoot(Path.GetFullPath(from)), Path.GetPathRoot(Path.GetFullPath(to)), StringComparison.OrdinalIgnoreCase);
        int skipped = 0;
        foreach (string entry in Directory.EnumerateFileSystemEntries(from).ToList())
        {
            string target = Path.Combine(to, Path.GetFileName(entry));
            if (Path.Exists(target)) { skipped++; continue; }
            progress.Report(Lang.T("models.fastflowlmModelsMoving") + Path.GetFileName(entry) + " …");
            bool isDir = Directory.Exists(entry);
            if (sameDrive)
            {
                if (isDir) Directory.Move(entry, target); else File.Move(entry, target);
                continue;
            }
            if (isDir)
            {
                CopyFolder(entry, target);
                Directory.Delete(entry, true);
            }
            else
            {
                File.Copy(entry, target);
                File.Delete(entry);
            }
        }
        return skipped;
    });

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (string d in Directory.GetDirectories(from)) CopyFolder(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>Windows: Eintrag „Programme und Features“ von FastFlowLM (Produktcode für msiexec /x, Installationsordner).</summary>
    [SupportedOSPlatform("windows")]
    public static (string Code, string? Location, string Name)? WindowsUninstallEntry()
    {
        foreach (string root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            foreach (RegistryKey hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using RegistryKey? k = hive.OpenSubKey(root);
                    if (k == null) continue;
                    foreach (string sub in k.GetSubKeyNames())
                    {
                        using RegistryKey? e = k.OpenSubKey(sub);
                        if (e?.GetValue("DisplayName") is not string name) continue;
                        if (!Regex.IsMatch(name, @"FastFlowLM|^flm\b", RegexOptions.IgnoreCase)) continue;
                        string? loc = e.GetValue("InstallLocation") as string;
                        return (sub, string.IsNullOrWhiteSpace(loc) ? null : loc.Trim().TrimEnd('\\'), name);
                    }
                }
                catch { }
            }
        return null;
    }

    // ------------------------------------------------------------------ Abfragen

    /// <summary>Version aus „flm version“, z. B. „v0.9.24“; null = nicht ermittelbar.</summary>
    public static async Task<string?> VersionAsync()
    {
        if (Exe is not string exe) return null;
        string text = await RunAsync(exe, "version", 20000);
        Match m = Regex.Match(text, @"v?(\d+\.\d+\.\d+(?:\.\d+)?)");
        return m.Success ? "v" + m.Groups[1].Value : null;
    }

    /// <summary>
    /// Geladene Modelle über „flm list --json --filter installed“. Das JSON-Format ist nicht dokumentiert: gesucht werden
    /// Texte der Form „familie:größe“ (Felder name/tag/model/id oder Listeneinträge); Einträge mit installed=false zählen nicht.
    /// Ohne verwertbares JSON wird die Textausgabe von „flm list --filter installed“ gelesen.
    /// </summary>
    public static async Task<List<string>?> ReadAsync()
    {
        if (Exe is not string exe) { Installed = null; return null; }
        try
        {
            var tags = new List<string>();
            string json = await RunAsync(exe, "list --json --filter installed", 30000);
            int start = json.IndexOfAny(new[] { '[', '{' });
            bool parsed = false;
            if (start >= 0)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(json[start..], new JsonDocumentOptions { AllowTrailingCommas = true });
                    Collect(doc.RootElement, tags);
                    parsed = true;
                }
                catch (JsonException) { }
            }
            if (!parsed)
            {
                string text = await RunAsync(exe, "list --filter installed", 30000);
                foreach (string line in text.Split('\n'))
                {
                    if (Regex.IsMatch(line, @"not[- ]installed|nicht", RegexOptions.IgnoreCase)) continue;
                    Match m = Regex.Match(line, @"(?<![\w.:-])([a-z0-9][\w.\-]*:[\w.\-]+)(?![\w:])", RegexOptions.IgnoreCase);
                    if (m.Success && !m.Value.Contains("://")) tags.Add(m.Groups[1].Value);
                }
            }
            Installed = tags.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
            return Installed;
        }
        catch { return Installed; }
    }

    private static readonly Regex TagForm = new(@"^[a-z0-9][\w.\-]*:[\w.\-]+$", RegexOptions.IgnoreCase);

    private static void Collect(JsonElement e, List<string> tags)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (JsonElement x in e.EnumerateArray())
                {
                    if (x.ValueKind == JsonValueKind.String && x.GetString() is string s && TagForm.IsMatch(s)) tags.Add(s);
                    else Collect(x, tags);
                }
                break;
            case JsonValueKind.Object:
                if (e.TryGetProperty("installed", out JsonElement inst) && inst.ValueKind == JsonValueKind.False) return;
                string? tag = null;
                foreach (string key in new[] { "tag", "name", "model", "id" })
                    if (e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String && v.GetString() is string t && TagForm.IsMatch(t))
                    { tag = t; break; }
                if (tag != null) { tags.Add(tag); return; }
                foreach (JsonProperty p in e.EnumerateObject())
                    if (p.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object) Collect(p.Value, tags);
                break;
        }
    }

    // ------------------------------------------------------------------ config.yaml

    /// <summary>Eintrag für ein Modell: Name „[FLM-NPU] tag“ bzw. „[FLM-GPU] tag“, flm serve auf dem Port von llama-swap, Prüfung über /health.</summary>
    public static List<string> NewBlock(string id, string tag, string? header = null)
    {
        var b = new List<string>
        {
            header ?? $"  {id}:   # FastFlowLM-Modell {tag} ({Device(tag)}), übernommen am {DateTime.Now:dd.MM.yyyy}",
            "    name: " + LlamaSettings.YamlText(ModelBlock.WithPrefix(PrefixKind(tag), tag)),
            $"    cmd: {CommandName()} serve {tag} --port ${{PORT}}",
            "    proxy: http://127.0.0.1:${PORT}",
            "    checkEndpoint: /health",
            // FastFlowLM wählt das Modell nach dem Feld "model" der Anfrage: dort den Tag statt der llama-swap-ID schicken
            $"    useModelName: {LlamaSettings.YamlText(tag)}",
            "    ttl: 900              # 15 Minuten ohne Anfrage -> Arbeitsspeicher frei",
        };
        // Bildverständnis aus dem Katalog (für den Local AI Chat)
        if (Find(tag) is { Vision: true }) ModelBlock.SetCommon(b, ModelBlock.ReadName(b), 900, true);
        return b;
    }

    /// <summary>Kontextlänge aus „--ctx-len N“ im cmd; null = Standard des Modells.</summary>
    public static int? ReadContext(IReadOnlyList<string> block) =>
        Regex.Match(string.Join("\n", block), @"(?m)^    cmd:.*?--ctx-len[ =](\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;

    /// <summary>„--ctx-len N“ im cmd setzen bzw. entfernen (null = Standard des Modells).</summary>
    public static void SetContext(List<string> b, int? tokens)
    {
        int c = b.FindIndex(z => Regex.IsMatch(z, @"^    cmd:"));
        if (c < 0) return;
        string line = Regex.Replace(b[c], @"\s+--ctx-len[ =]\d+", "");
        if (tokens is int k)
        {
            // hinter den Port, vor einen Kommentar am Zeilenende
            Match port = Regex.Match(line, @"--port\s+\S+");
            line = port.Success ? line.Insert(port.Index + port.Length, $" --ctx-len {k}") : line.TrimEnd() + $" --ctx-len {k}";
        }
        b[c] = line;
    }

    /// <summary>Ein geladenes Modell als neuen Eintrag in der Gruppe npu bzw. gpu anlegen. Gibt die ID zurück.</summary>
    public static string AddEntry(string tag, string name, int ttl, bool vision, int? context)
    {
        string file = Paths.SwapConfig;
        if (!File.Exists(file)) throw new Exception(Lang.T("models.configYamlMissing"));
        HashSet<string> ids = ConfigFile.ModelIds(File.ReadAllLines(file));
        string id = ConfigFile.FreeId(SuggestId(tag), ids);
        List<string> b = NewBlock(id, tag);
        ModelBlock.SetCommon(b, ModelBlock.WithPrefix(PrefixKind(tag), name), ttl, vision);
        SetContext(b, context);
        ConfigFile.Insert(Marker, new[] { (id, b) }, GroupFor(tag));
        return id;
    }

    /// <summary>Vorschlag für die ID: „npu-“ bzw. „gpu-“ und der Tag mit „-“ statt „:“.</summary>
    public static string SuggestId(string tag) => Device(tag).ToLowerInvariant() + "-" + tag.Replace(':', '-');

    /// <summary>
    /// Vorhandene FastFlowLM-Einträge in die Gruppe ihres Geräts verschieben (früher standen auch GPU-Modelle in npu).
    /// Gibt die verschobenen IDs zurück.
    /// </summary>
    public static List<string> AdjustGroups()
    {
        var moved = new List<string>();
        if (!File.Exists(Paths.SwapConfig)) return moved;
        foreach (ConfigFile.Model m in ConfigFile.Models().Where(m => m.Kind == "FastFlowLM"))
        {
            string wanted = GroupFor(m.FlmTag);
            if (ConfigFile.GroupOf(m.Id) == wanted || ConfigFile.Block(m.Id) is not List<string> b) continue;
            ConfigFile.ReplaceBlock(m.Id, b, wanted);
            moved.Add(m.Id);
        }
        return moved;
    }

    /// <summary>Neue geladene Modelle (in config.yaml noch ohne „flm serve &lt;tag&gt;“) eintragen. Gibt die neuen IDs zurück.</summary>
    public static List<string> Apply(IReadOnlyList<string> installed)
    {
        var added = new List<string>();
        string file = Paths.SwapConfig;
        if (!File.Exists(file) || installed.Count == 0) return added;
        string[] lines = File.ReadAllLines(file);
        var used = Regex.Matches(string.Join("\n", lines), ServePattern).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> ids = ConfigFile.ModelIds(lines);
        var blocks = new List<(string Id, List<string> Lines, string Group)>();
        foreach (string tag in installed.Where(t => !used.Contains(t)))
        {
            string id = ConfigFile.FreeId(SuggestId(tag), ids);
            ids.Add(id);
            blocks.Add((id, NewBlock(id, tag), GroupFor(tag)));
            added.Add(id);
        }
        foreach (var g in blocks.GroupBy(x => x.Group))
            ConfigFile.Insert(Marker, g.Select(x => (x.Id, x.Lines)).ToList(), g.Key);
        return added;
    }

    // ------------------------------------------------------------------ Proxy

    /// <summary>Proxy des Systems für Downloads (Windows: Internetoptionen; Linux: https_proxy), null = direkt.</summary>
    public static string? SystemProxy()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return Environment.GetEnvironmentVariable("https_proxy") ?? Environment.GetEnvironmentVariable("HTTPS_PROXY");
            var target = new Uri("https://huggingface.co/");
            Uri? p = WebRequest.GetSystemWebProxy().GetProxy(target);
            return p == null || p == target || p.Host == target.Host ? null : p.GetLeftPart(UriPartial.Authority);
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ Hilfen

    /// <summary>Programm unsichtbar ausführen, Ausgabe (stdout + stderr) zurückgeben.</summary>
    private static async Task<string> RunAsync(string exe, string arguments, int ms)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["FLM_DISABLE_UPDATE_CHECK"] = "1";
        using Process p = Process.Start(psi) ?? throw new Exception(Lang.T("models.flmDoesNotStart"));
        Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(ms);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
        return await o + "\n" + await e;
    }
}
