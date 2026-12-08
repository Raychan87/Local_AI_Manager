using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Local_KI_Manager;

/// <summary>
/// FastFlowLM: kleine Sprachmodelle auf der NPU von AMD Ryzen AI (XDNA2). Das Programm „flm“ wird fest installiert
/// (Windows: flm-setup.msi von GitHub, Linux: .deb und NPU-Treiber per apt). Modelle lädt man im Modellfenster, Reiter
/// „FastFlowLM“ („flm pull“, Flm.Catalog.cs); geladene Modelle übernimmt der Manager wie Strata-Presets automatisch als Einträge in config.yaml:
/// je Modell „flm serve &lt;tag&gt; --port ${PORT}“, in der Gruppe npu (bleibt neben einem GPU-Modell geladen).
/// </summary>
internal static partial class Flm
{
    public const string Marker = "  # --- vom Local KI Manager hinzugefügt (FastFlowLM, NPU) – darf angepasst werden ---";
    public const string Group = "npu";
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

    /// <summary>Ordner der Modelle: FLM_MODEL_PATH, sonst Windows %USERPROFILE%\.flm\models, Linux ~/.config/flm/models.</summary>
    public static string ModelFolder
    {
        get
        {
            if (Environment.GetEnvironmentVariable("FLM_MODEL_PATH") is { Length: > 0 } env) return env;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return OperatingSystem.IsWindows() ? Path.Combine(home, ".flm", "models") : Path.Combine(home, ".config", "flm", "models");
        }
    }

    // ------------------------------------------------------------------ Modellordner unter Data\

    /// <summary>Gewünschter Modellordner: Data/Models/flm im LokalKI-Ordner, wie bei den übrigen Werkzeugen.</summary>
    public static string WantedModelFolder => Path.Combine(Paths.Root, "Data", "Models", "flm");

    /// <summary>Läuft gerade ein flm (z. B. „flm serve“ unter llama-swap)? Dann wird nichts verschoben.</summary>
    public static bool Running => System.Diagnostics.Process.GetProcessesByName("flm").Length > 0;

    public static bool SamePath(string? a, string? b) =>
        a != null && b != null && string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
                                                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// FLM_MODEL_PATH auf <see cref="WantedModelFolder"/> setzen: Windows dauerhaft als Benutzervariable (gilt auch für ein
    /// selbst gestartetes flm), immer auch für diesen Prozess – llama-swap und flm erben sie beim nächsten Start.
    /// Laut FastFlowLM-Doku (fastflowlm.com/docs/instructions/cli) wird die Variable beim Start von flm gelesen.
    /// </summary>
    public static void UseWantedModelFolder()
    {
        string folder = WantedModelFolder;
        Directory.CreateDirectory(folder);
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
            progress.Report("FastFlowLM-Modelle: verschiebe " + Path.GetFileName(entry) + " …");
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

    /// <summary>Eintrag für ein Modell: Name „[NPU] tag“, flm serve auf dem Port von llama-swap, Prüfung über /health.</summary>
    public static List<string> NewBlock(string id, string tag, string? header = null)
    {
        var b = new List<string>
        {
            header ?? $"  {id}:   # FastFlowLM-Modell {tag} (NPU), übernommen am {DateTime.Now:dd.MM.yyyy}",
            "    name: " + LlamaSettings.YamlText(ModelBlock.WithPrefix("FastFlowLM", tag)),
            $"    cmd: {CommandName()} serve {tag} --port ${{PORT}}",
            "    proxy: http://127.0.0.1:${PORT}",
            "    checkEndpoint: /health",
            // FastFlowLM wählt das Modell nach dem Feld "model" der Anfrage: dort den Tag statt der llama-swap-ID schicken
            $"    useModelName: {LlamaSettings.YamlText(tag)}",
            "    ttl: 900              # 15 Minuten ohne Anfrage -> Arbeitsspeicher frei",
        };
        // Bildverständnis aus dem Katalog (für den Local KI Chat)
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

    /// <summary>Ein geladenes Modell als neuen Eintrag in der Gruppe npu anlegen. Gibt die ID zurück.</summary>
    public static string AddEntry(string tag, string name, int ttl, bool vision, int? context)
    {
        string file = Paths.SwapConfig;
        if (!File.Exists(file)) throw new Exception("config.yaml fehlt.");
        HashSet<string> ids = ConfigFile.ModelIds(File.ReadAllLines(file));
        string id = ConfigFile.FreeId(SuggestId(tag), ids);
        List<string> b = NewBlock(id, tag);
        ModelBlock.SetCommon(b, ModelBlock.WithPrefix("FastFlowLM", name), ttl, vision);
        SetContext(b, context);
        ConfigFile.Insert(Marker, new[] { (id, b) }, Group);
        return id;
    }

    /// <summary>Vorschlag für die ID: „npu-“ und der Tag mit „-“ statt „:“.</summary>
    public static string SuggestId(string tag) => "npu-" + tag.Replace(':', '-');

    /// <summary>Neue geladene Modelle (in config.yaml noch ohne „flm serve &lt;tag&gt;“) eintragen. Gibt die neuen IDs zurück.</summary>
    public static List<string> Apply(IReadOnlyList<string> installed)
    {
        var added = new List<string>();
        string file = Paths.SwapConfig;
        if (!File.Exists(file) || installed.Count == 0) return added;
        string[] lines = File.ReadAllLines(file);
        var used = Regex.Matches(string.Join("\n", lines), ServePattern).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> ids = ConfigFile.ModelIds(lines);
        var blocks = new List<(string, List<string>)>();
        foreach (string tag in installed.Where(t => !used.Contains(t)))
        {
            string id = ConfigFile.FreeId(SuggestId(tag), ids);
            ids.Add(id);
            blocks.Add((id, NewBlock(id, tag)));
            added.Add(id);
        }
        if (blocks.Count > 0) ConfigFile.Insert(Marker, blocks, Group);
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
        using Process p = Process.Start(psi) ?? throw new Exception("flm startet nicht");
        Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(ms);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
        return await o + "\n" + await e;
    }
}
