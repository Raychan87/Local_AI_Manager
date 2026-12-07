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
/// (Windows: flm-setup.msi von GitHub, Linux: .deb und NPU-Treiber per apt). Modelle lädt man mit „flm pull“ (Fenster
/// „NPU-Modelle …“); geladene Modelle übernimmt der Manager wie Strata-Presets automatisch als Einträge in config.yaml:
/// je Modell „flm serve &lt;tag&gt; --port ${PORT}“, in der Gruppe npu (bleibt neben einem GPU-Modell geladen).
/// </summary>
internal static class Flm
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
    public static List<string> NewBlock(string id, string tag, string? header = null) => new()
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
            string id = ConfigFile.FreeId("npu-" + tag.Replace(':', '-'), ids);
            ids.Add(id);
            blocks.Add((id, NewBlock(id, tag)));
            added.Add(id);
        }
        if (blocks.Count > 0) ConfigFile.Insert(Marker, blocks, Group);
        return added;
    }

    // ------------------------------------------------------------------ Modelle laden (Fenster)

    /// <summary>
    /// Modelle laden oder entfernen: Konsolen- bzw. Terminalfenster mit „flm list“ und einer Eingabe (Tag laden, „-tag“ entfernen,
    /// leer = fertig). Downloads laufen über den Proxy des Systems (HTTPS_PROXY), lokale Adressen nicht.
    /// </summary>
    public static async Task ModelWindowAsync()
    {
        if (Exe is not string exe) throw new Exception("FastFlowLM ist nicht installiert.");
        string work = Path.Combine(Paths.Root, "Tools", "_installation");
        Directory.CreateDirectory(work);
        string? proxy = SystemProxy();
        if (OperatingSystem.IsWindows())
        {
            string script = Path.Combine(work, "flm-modelle.cmd");
            var sb = new StringBuilder("@echo off\r\nchcp 65001 >nul\r\n");
            if (proxy != null) sb.Append($"set \"HTTPS_PROXY={proxy}\"\r\nset \"HTTP_PROXY={proxy}\"\r\nset \"NO_PROXY=localhost,127.0.0.1,::1\"\r\n");
            sb.Append($"set \"FLM={exe}\"\r\n" +
                      ":loop\r\ncls\r\necho FastFlowLM - Modelle fuer die NPU\r\necho.\r\n" +
                      "\"%FLM%\" list\r\necho.\r\n" +
                      "echo Modell laden: Namen eingeben, z. B. qwen3.5:4b   -   entfernen: -name, z. B. -qwen3.5:4b\r\n" +
                      "set \"TAG=\"\r\nset /p TAG=Eingabe (leer = fertig): \r\n" +
                      "if \"%TAG%\"==\"\" exit /b 0\r\n" +
                      "if \"%TAG:~0,1%\"==\"-\" (\"%FLM%\" remove %TAG:~1%) else (\"%FLM%\" pull %TAG%)\r\n" +
                      "echo.\r\npause\r\ngoto loop\r\n");
            await File.WriteAllTextAsync(script, sb.ToString(), new UTF8Encoding(false));
            await Platform.TerminalAsync($"\"{script}\"", "FastFlowLM-Modelle", Paths.Root, Paths.Log("flm-modelle.log"));
            try { File.Delete(script); } catch { }
        }
        else
        {
            string q = Platform.Quote(exe);
            string env = proxy != null ? $"export HTTPS_PROXY={Platform.Quote(proxy)} HTTP_PROXY={Platform.Quote(proxy)} NO_PROXY=localhost,127.0.0.1,::1\n" : "";
            await Platform.TerminalAsync(
                env +
                "while true; do\n" +
                "  clear; echo 'FastFlowLM - Modelle für die NPU'; echo\n" +
                $"  {q} list; echo\n" +
                "  echo 'Modell laden: Namen eingeben, z. B. qwen3.5:4b   -   entfernen: -name, z. B. -qwen3.5:4b'\n" +
                "  printf 'Eingabe (leer = fertig): '; read tag || break\n" +
                "  [ -z \"$tag\" ] && break\n" +
                $"  case \"$tag\" in -*) {q} remove \"${{tag#-}}\" ;; *) {q} pull \"$tag\" ;; esac\n" +
                "  echo; printf 'Enter …'; read _\n" +
                "done",
                "FastFlowLM-Modelle", Paths.Root, Paths.Log("flm-modelle.log"));
        }
        await ReadAsync();
    }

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
