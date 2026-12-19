using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Mehrere Modelle zugleich im Grafikspeicher (Entscheidung des Nutzers 19.12.2026): Beim Erzeugen von config.aktiv.yaml
/// wird aus den Gruppen der Kapazitäts-Router von llama-swap (ab v267). config.yaml selbst bleibt unverändert.
/// <list type="bullet">
/// <item>Vorrat gpu = VRAM minus Reserve (MB); jedes GPU-Modell meldet seinen Bedarf: gemessen („Testen“, gleicher Befehl),
/// sonst geschätzt (llama.cpp aus dem Modellkopf, Basalt aus der Dateigröße), sonst der ganze Vorrat (wie bisher exklusiv).</item>
/// <item>llama-swap entlädt erst, wenn ein neues Modell nicht mehr passt (evict_cost: ComfyUI zuletzt).</item>
/// <item>ComfyUI bleibt geladen (ttl 0, ~200 MB im Leerlauf, gemessen 19.12.2026). Jedes GPU-Modell startet über
/// Config/llama-swap/gpu-gate.py: Das Tor wartet, solange ComfyUI ein Bild erzeugt, und lässt ComfyUI seine Bildmodelle
/// freigeben (/free), wenn der freie VRAM nicht reicht.</item>
/// <item>Gruppe npu: Vorrat npu = 1 (immer nur ein NPU-Modell); Gruppe cpu: kein Bedarf, bleibt immer geladen.</item>
/// <item>metadata.gpu_mb je GPU-Modell: daran erkennt der Bild-MCP, welche Modelle er vor einem Bildauftrag entladen kann.</item>
/// </list>
/// Ohne NVIDIA-Grafikkarte bleibt alles bei den Gruppen.
/// </summary>
internal static class GpuRouter
{
    public const string ComfyId = "comfyui_auto";
    /// <summary>Bedarf von ComfyUI im Leerlauf (gemessen ~200 MB) mit Spielraum.</summary>
    private const int ComfyIdleMb = 500;

    /// <summary>Läuft llama-swap mit dem Kapazitäts-Router (gesetzt beim letzten Erzeugen der Konfiguration).</summary>
    public static bool Active { get; private set; }

    private static int? totalVramMb;

    /// <summary>Statusdatei des Tors für ein Modell (relativ zum Local_AI-Ordner, wie in cmd).</summary>
    public static string StatusFile(string id) => $"Data/Logs/gpu-gate-{Regex.Replace(id, @"[^\w.-]", "_")}.txt";

    /// <summary>„wartet auf ComfyUI“, solange das Tor des Modells wartet (Datei jünger als 5 s), sonst null.</summary>
    public static string? PhaseOf(string id)
    {
        try
        {
            string f = Path.Combine(Paths.Root, Paths.Native(StatusFile(id)));
            return File.Exists(f) && DateTime.Now - File.GetLastWriteTime(f) < TimeSpan.FromSeconds(5) ? Lang.T("status.waitingForComfy") : null;
        }
        catch { return null; }
    }

    /// <summary>Konfiguration für llama-swap umbauen. Ohne Grafikkarte oder ohne Gruppen: unverändert (Active = false).</summary>
    public static List<string> Apply(List<string> lines)
    {
        Active = false;
        int pool = PoolMb();
        var (groupsFrom, groupsUntil) = ConfigFile.GroupRange(lines);
        if (pool <= 0 || groupsFrom < 0 || lines.Any(z => z.StartsWith("routing:", StringComparison.Ordinal))) return lines;

        bool comfy = Setup.ComfyPresent();
        int comfyPort = comfy ? FreePort() : 0;
        string python = Path.GetRelativePath(Paths.Root, Paths.Python).Replace('\\', '/');
        var tests = ModelTests.All();

        // Gruppen merken, dann den Abschnitt groups: durch routing: ersetzen
        var result = new List<string>(lines);
        var group = new Dictionary<string, string?>();
        foreach (string id in ModelIds(lines)) group[id] = ConfigFile.GroupOf(lines, id);
        result.RemoveRange(groupsFrom, groupsUntil - groupsFrom);
        result.InsertRange(groupsFrom, new[]
        {
            "# Kapazitäts-Router (vom Local AI Manager statt groups): Modelle bleiben nebeneinander geladen, solange sie in den",
            "# Grafikspeicher passen (gpu in MB); npu: immer nur ein NPU-Modell. ComfyUI wird zuletzt entladen.",
            "routing:",
            "  router:",
            "    use: capacity",
            "    settings:",
            "      capacity:",
            "        pools:",
            $"          gpu: {pool}",
            "          npu: 1",
            "",
        });

        // Modellblöcke von hinten nach vorn ändern (Zeilennummern davor bleiben gültig)
        foreach (string id in group.Keys.Reverse())
        {
            int head = HeaderRow(result, id);
            if (head < 0) continue;
            int end = BlockEnd(result, head);
            List<string> block = result.GetRange(head, end - head);
            if (Regex.IsMatch(string.Join("\n", block), @"(?m)^\s+unlisted:\s*true")) continue;   // ausgeblendet: startet ohnehin nicht

            var extra = new List<string>();
            string? g = group[id];
            if (id == ComfyId)
            {
                if (!comfy) continue;
                for (int i = 0; i < block.Count; i++)
                {
                    block[i] = block[i].Replace("${PORT}", comfyPort.ToString(CultureInfo.InvariantCulture));
                    if (Regex.IsMatch(block[i], @"^\s{4}ttl:")) block[i] = "    ttl: 0                 # vom Local AI Manager: ComfyUI bleibt geladen (Kapazitäts-Router)";
                }
                if (!block.Any(z => Regex.IsMatch(z, @"^\s{4}ttl:"))) extra.Add("    ttl: 0");
                extra.AddRange(new[] { "    capacities:", $"      gpu: {ComfyIdleMb}", "    evict_cost: 1000" });
            }
            else if (g is "cpu") continue;
            else if (g is "npu") extra.AddRange(new[] { "    capacities:", "      npu: 1" });
            else
            {
                // höchstens Vorrat minus ComfyUI im Leerlauf: ComfyUI wird nie wegen eines Modells beendet, den Platz
                // seiner Bildmodelle macht das Tor per /free frei
                int most = comfy ? pool - ComfyIdleMb : pool;
                int need = Math.Clamp(NeedMb(id, block, tests) ?? most, 256, most);
                extra.AddRange(new[] { "    capacities:", $"      gpu: {need}", "    evict_cost: 10" });
                if (comfy && File.Exists(Path.Combine(Paths.Root, "Config", "llama-swap", "gpu-gate.py"))) Gate(block, $"{python} -I Config/llama-swap/gpu-gate.py --comfy http://127.0.0.1:{comfyPort} --need {need} --status {StatusFile(id)} --");
                AddMetadata(block, $"gpu_mb: {need}");
            }
            block.InsertRange(TrimmedEnd(block), extra);
            result.RemoveRange(head, end - head);
            result.InsertRange(head, block);
        }
        Active = true;
        return result;
    }

    /// <summary>VRAM in MB minus Reserve für Windows bzw. den Desktop; 0 = keine NVIDIA-Grafikkarte.</summary>
    private static int PoolMb()
    {
        totalVramMb ??= Task.Run(SystemInfo.GpuAsync).GetAwaiter().GetResult()?.VramTotalMb ?? 0;
        return totalVramMb > 0 ? totalVramMb.Value - (int)(LlamaModels.Reserve >> 20) : 0;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Bedarf in MB: gemessen mit demselben Befehl (+5 %), sonst geschätzt (+10 %), sonst null.</summary>
    private static int? NeedMb(string id, List<string> block, Dictionary<string, Dictionary<string, TestResult>> tests)
    {
        string cmd = Normalize(CmdText(block));
        if (tests.TryGetValue(id, out var modes))
            foreach (TestResult r in modes.Values)
                if (Normalize(r.Cmd) == cmd && r.VramGb > 0) return (int)(r.VramGb * 1024 * 1.05);
        try
        {
            string b = string.Join("\n", block);
            if (b.Contains("${llama}") || b.Contains("llama-server", StringComparison.OrdinalIgnoreCase))
            {
                LlamaSettings e = LlamaSettings.FromBlock(block);
                if (e.Placement == Placement.Cpu) return 256;
                if (Gguf.Read(e.ModelFile) is not GgufInfo info) return null;
                long mm = e.MmprojFile is string f && File.Exists(f) ? new FileInfo(f).Length : 0;
                int ngl = e.Placement == Placement.Mixed ? e.GpuLayers : 999;
                Estimate est = VramEstimate.Calculate(info, e.Context, ngl, e.CpuMoe, e.CacheK, e.CacheV, e.FlashAttn != "off", mm, false);
                return (int)((est.Gpu >> 20) * 1.1);
            }
            if (Basalt.IsBlock(b) && Basalt.FileOf(b) is string pack && File.Exists(Basalt.Full(pack)))
                return (int)((new FileInfo(Basalt.Full(pack)).Length >> 20) * 1.1) + 500;
        }
        catch { }
        return null;
    }

    /// <summary>Text des Startbefehls (cmd: einzeilig oder als Block mit | bzw. >).</summary>
    private static string CmdText(List<string> block)
    {
        int c = block.FindIndex(z => Regex.IsMatch(z, @"^\s{4}cmd:"));
        if (c < 0) return "";
        string first = Regex.Replace(block[c], @"^\s{4}cmd:\s*", "");
        if (!Regex.IsMatch(first, @"^[|>][+-]?\s*(#.*)?$")) return first;
        var parts = new List<string>();
        for (int i = c + 1; i < block.Count && (block[i].Trim().Length == 0 || Indent(block[i]) > 4); i++) parts.Add(block[i].Trim());
        return string.Join(" ", parts);
    }

    private static string Normalize(string cmd) => Regex.Replace(cmd.Replace("\\\n", " "), @"\s+", " ").Trim();

    /// <summary>Tor vor den Startbefehl setzen: einzeilig davor, bei einem Block als erste Zeile.</summary>
    private static void Gate(List<string> block, string gate)
    {
        int c = block.FindIndex(z => Regex.IsMatch(z, @"^\s{4}cmd:"));
        if (c < 0) return;
        string first = Regex.Replace(block[c], @"^\s{4}cmd:\s*", "");
        if (!Regex.IsMatch(first, @"^[|>][+-]?\s*(#.*)?$")) { block[c] = "    cmd: " + gate + " " + first; return; }
        int inner = c + 1 < block.Count ? Math.Max(6, Indent(block[c + 1])) : 6;
        block.Insert(c + 1, new string(' ', inner) + gate);
    }

    /// <summary>Eintrag unter metadata: ergänzen (Abschnitt anlegen, falls er fehlt).</summary>
    private static void AddMetadata(List<string> block, string entry)
    {
        int m = block.FindIndex(z => Regex.IsMatch(z, @"^\s{4}metadata:\s*(#.*)?$"));
        if (m >= 0) block.Insert(m + 1, "      " + entry);
        else block.InsertRange(TrimmedEnd(block), new[] { "    metadata:", "      " + entry });
    }

    /// <summary>Ende des Blocks ohne Leer- und Kommentarzeilen am Schluss.</summary>
    private static int TrimmedEnd(List<string> block)
    {
        int end = block.Count;
        while (end > 1 && (block[end - 1].Trim().Length == 0 || block[end - 1].TrimStart().StartsWith('#'))) end--;
        return end;
    }

    private static int Indent(string z) => z.Length - z.TrimStart(' ').Length;

    private static int ModelsRow(List<string> lines) => lines.FindIndex(z => z.StartsWith("models:", StringComparison.Ordinal));

    private static bool TopLevel(string z) => z.Length > 0 && !char.IsWhiteSpace(z[0]) && !z.StartsWith('#');

    /// <summary>IDs der Modelle unter models: in Dateireihenfolge.</summary>
    private static List<string> ModelIds(List<string> lines)
    {
        var ids = new List<string>();
        for (int i = ModelsRow(lines) + 1; i > 0 && i < lines.Count && !TopLevel(lines[i]); i++)
            if (Regex.Match(lines[i], @"^  ([^\s#][^:]*):\s*(#.*)?$") is { Success: true } m) ids.Add(m.Groups[1].Value.Trim().Trim('"'));
        return ids;
    }

    private static int HeaderRow(List<string> lines, string id)
    {
        for (int i = ModelsRow(lines) + 1; i > 0 && i < lines.Count && !TopLevel(lines[i]); i++)
            if (Regex.IsMatch(lines[i], $@"^  ""?{Regex.Escape(id)}""?:\s*(#.*)?$")) return i;
        return -1;
    }

    /// <summary>Ende des Blocks (exklusiv): eingerückte und leere Zeilen, ohne die Leerzeilen am Schluss.</summary>
    private static int BlockEnd(List<string> lines, int header)
    {
        int j = header + 1;
        while (j < lines.Count && (lines[j].Trim().Length == 0 || Indent(lines[j]) > 2)) j++;
        while (j > header + 1 && lines[j - 1].Trim().Length == 0) j--;
        return j;
    }
}
