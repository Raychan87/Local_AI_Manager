using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Modelle in Config\llama-swap\config.yaml eintragen, ohne Bestehendes zu ändern: neuer Block in einem markierten
/// Abschnitt am Ende von "models:", Name in eine Gruppe (gpu/cpu), vorher Sicherung config.yaml.bak-&lt;Zeit&gt;.
/// </summary>
internal static class ConfigFile
{
    /// <summary>Modell-IDs (oberste Schlüssel unter models:).</summary>
    public static HashSet<string> ModelIds(IEnumerable<string> lines) =>
        Regex.Matches(string.Join("\n", lines), @"(?m)^  ([^\s#][^:]*):").Select(m => m.Groups[1].Value.Trim().Trim('"'))
             .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Freie ID aus einem Vorschlag (klein, nur a-z0-9-, bei Bedarf -2, -3 …).</summary>
    public static string FreeId(string suggestion, ISet<string> usedBytes)
    {
        string basis = Regex.Replace(suggestion.ToLowerInvariant(), "[^a-z0-9._]+", "-").Trim('-', '.');
        if (basis.Length == 0) basis = "modell";
        string id = basis;
        for (int n = 2; usedBytes.Contains(id); n++) id = basis + "-" + n;
        return id;
    }

    /// <summary>
    /// Blöcke (je Modell die Zeilen ab "  id:") unter der Markierung einfügen und die IDs in groups → gruppe → members eintragen.
    /// </summary>
    public static void Insert(string marker, IReadOnlyList<(string Id, List<string> Lines)> models2, string groupName)
    {
        string file = Paths.SwapConfig;
        var lines = File.ReadAllLines(file).ToList();

        int models = lines.FindIndex(z => z.StartsWith("models:", StringComparison.Ordinal));
        if (models < 0) throw new Exception(Lang.T("core.configYamlHasNo"));
        // Ende des Abschnitts: unter der eigenen Markierung zuerst deren Ende, sonst das Ende von models:
        int end = lines.FindIndex(models + 1, z => z.Length > 0 && !char.IsWhiteSpace(z[0]) && !z.StartsWith('#'));
        if (end < 0) end = lines.Count;
        int mark = lines.FindIndex(models + 1, z => z == marker);
        if (mark >= 0 && mark < end)
        {
            // hinter den letzten Block dieser Markierung (bis zur nächsten Markierung "  # --- " oder Abschnittsende)
            int next = lines.FindIndex(mark + 1, z => z.StartsWith("  # --- ", StringComparison.Ordinal));
            if (next >= 0 && next < end) end = next;
        }
        int insert = end;
        while (insert > models + 1 && (lines[insert - 1].Trim().Length == 0 || lines[insert - 1].StartsWith('#')))
            insert--;

        var block = new List<string>();
        if (mark < 0) block.AddRange(new[] { "", marker });
        foreach (var (_, z) in models2) { block.Add(""); block.AddRange(z); }
        lines.InsertRange(insert, block);

        InGroup(lines, models2.Select(m => m.Id), groupName);
        Save(lines);
        ManagerLog.Event($"config.yaml: eingetragen {string.Join(", ", models2.Select(m => m.Id))} (Gruppe {groupName})");
    }

    /// <summary>IDs in groups → gruppe → members anhängen.</summary>
    private static void InGroup(List<string> lines, IEnumerable<string> ids, string groupName)
    {
        int groups = lines.FindIndex(z => z.StartsWith("groups:", StringComparison.Ordinal));
        int g = groups < 0 ? -1 : lines.FindIndex(groups + 1, z => Regex.IsMatch(z, $@"^  {Regex.Escape(groupName)}:\s*(#.*)?$"));
        if (g < 0 && groupName is "gpu" or "cpu" or "npu")
        {
            // Gruppe fehlt (z. B. cpu in einer neuen config.yaml): am Ende von groups: anlegen, groups: notfalls auch
            if (groups < 0) { lines.AddRange(new[] { "", "groups:" }); groups = lines.Count - 1; }
            var (_, until) = GroupRange(lines);
            int at = until;
            while (at > groups + 1 && lines[at - 1].Trim().Length == 0) at--;
            lines.InsertRange(at, groupName switch
            {
                "gpu" => new[] { "  # Teilen sich die GPU: immer nur eines davon geladen", "  gpu:", "    swap: true", "    exclusive: true", "    members:" },
                // NPU (FastFlowLM): immer nur ein Modell, bleibt aber neben einem GPU- oder CPU-Modell geladen
                "npu" => new[] { "  # NPU-Modelle (FastFlowLM): immer nur eines geladen, bleibt neben GPU-Modellen geladen", "  npu:", "    swap: true", "    exclusive: false", "    persistent: true", "    members:" },
                _ => new[] { "  # CPU-Modelle bleiben geladen, egal was auf der GPU passiert", "  cpu:", "    swap: false", "    exclusive: false", "    persistent: true", "    members:" },
            });
            g = lines.FindIndex(groups + 1, z => Regex.IsMatch(z, $@"^  {Regex.Escape(groupName)}:\s*(#.*)?$"));
        }
        int members = g < 0 ? -1 : lines.FindIndex(g + 1, z => Regex.IsMatch(z, @"^    members:\s*(#.*)?$"));
        if (members < 0) return;
        int latest = members;
        for (int i = members + 1; i < lines.Count && Regex.IsMatch(lines[i], @"^\s{6,}-\s"); i++) latest = i;
        lines.InsertRange(latest + 1, ids.Select(id => $"      - {id}   # vom Local AI Manager"));
    }

    /// <summary>Bereich des Abschnitts groups: (Start, Ende exklusiv) oder (-1, -1).</summary>
    internal static (int From, int Until) GroupRange(IReadOnlyList<string> lines)
    {
        int src = -1;
        for (int i = 0; i < lines.Count; i++) if (lines[i].StartsWith("groups:", StringComparison.Ordinal)) { src = i; break; }
        if (src < 0) return (-1, -1);
        int until = src + 1;
        while (until < lines.Count && (lines[until].Length == 0 || char.IsWhiteSpace(lines[until][0]) || lines[until].StartsWith('#'))) until++;
        return (src, until);
    }

    /// <summary>Gruppe (gpu, cpu, …), in der das Modell steht, oder null.</summary>
    public static string? GroupOf(string id) => GroupOf(File.ReadAllLines(Paths.SwapConfig), id);

    internal static string? GroupOf(IReadOnlyList<string> lines, string id)
    {
        var (src, until) = GroupRange(lines);
        string? current = null;
        for (int i = src + 1; src >= 0 && i < until; i++)
        {
            Match g = Regex.Match(lines[i], @"^  ([^\s#][^:]*):");
            if (g.Success) { current = g.Groups[1].Value.Trim(); continue; }
            if (Regex.IsMatch(lines[i], $@"^\s{{6,}}-\s+""?{Regex.Escape(id)}""?\s*(#.*)?$")) return current;
        }
        return null;
    }

    /// <summary>Zeilen des Modell-Blocks (ab "  id:"), oder null.</summary>
    public static List<string>? Block(string id)
    {
        string[] lines = File.ReadAllLines(Paths.SwapConfig);
        int i = HeaderRow(lines, id);
        return i < 0 ? null : lines[i..BlockEnd(lines, i)].ToList();
    }

    private static int HeaderRow(IReadOnlyList<string> lines, string id)
    {
        int models = -1;
        for (int k = 0; k < lines.Count; k++) if (lines[k].StartsWith("models:", StringComparison.Ordinal)) { models = k; break; }
        for (int k = models + 1; models >= 0 && k < lines.Count; k++)
        {
            if (lines[k].Length > 0 && !char.IsWhiteSpace(lines[k][0]) && !lines[k].StartsWith('#')) break;
            if (Regex.IsMatch(lines[k], $@"^  ""?{Regex.Escape(id)}""?:\s*(#.*)?$")) return k;
        }
        return -1;
    }

    /// <summary>Block eines Modells ersetzen und es (falls gruppe != null) in genau diese Gruppe verschieben.</summary>
    public static void ReplaceBlock(string id, List<string> updated, string? groupName)
    {
        var lines = File.ReadAllLines(Paths.SwapConfig).ToList();
        int i = HeaderRow(lines, id);
        if (i < 0) throw new Exception(Lang.T("core.model0IsNot", id));
        int j = BlockEnd(lines.ToArray(), i);
        lines.RemoveRange(i, j - i);
        lines.InsertRange(i, updated);
        if (groupName != null && GroupOf(id) != groupName)
        {
            var (src, until) = GroupRange(lines);
            if (src >= 0)
                for (int k = until - 1; k > src; k--)
                    if (Regex.IsMatch(lines[k], $@"^\s{{6,}}-\s+""?{Regex.Escape(id)}""?\s*(#.*)?$")) lines.RemoveAt(k);
            InGroup(lines, new[] { id }, groupName);
        }
        Save(lines);
    }

    /// <summary>Ein Modell aus config.yaml: ID, Anzeigename, Art und genutzte Dateien.</summary>
    internal sealed record Model(string Id, string? Name, string Kind, string? StrataPreset, List<string> Gguf, string? FlmTag = null)
    {
        public override string ToString() => $"{Name ?? Id}   [{Kind}: {Id}]";

        /// <summary>Art für den Namensvorsatz: wie Kind, bei FastFlowLM je nach Gerät („[FLM-NPU] “ / „[FLM-GPU] “).</summary>
        public string PrefixKind => Kind == "FastFlowLM" ? Flm.PrefixKind(FlmTag) : Kind;
    }

    /// <summary>Alle Modelle unter models: (Blöcke wie in Setup.ActiveConfig).</summary>
    public static List<Model> Models()
    {
        var list = new List<Model>();
        string[] lines = File.ReadAllLines(Paths.SwapConfig);
        int start = Array.FindIndex(lines, z => z.StartsWith("models:", StringComparison.Ordinal));
        for (int i = start + 1; start >= 0 && i < lines.Length; i++)
        {
            if (lines[i].Length > 0 && !char.IsWhiteSpace(lines[i][0]) && !lines[i].StartsWith('#')) break;
            Match header = Regex.Match(lines[i], "^  ([^\\s#][^:]*):\\s*(#.*)?$");
            if (!header.Success) continue;
            int j = BlockEnd(lines, i);
            string b = string.Join("\n", lines[(i + 1)..j]);
            Match preset = Regex.Match(b, Strata.PresetPattern);
            string kind = preset.Success || b.Contains("strata-serve", StringComparison.OrdinalIgnoreCase) ? "Strata"
                       : ExLlama.IsBlock(b) ? "exllamav3"
                       : Flm.IsBlock(b) ? "FastFlowLM"
                       : Basalt.IsBlock(b) ? Basalt.Kind
                       : b.Contains("${llama}") || b.Contains("llama-server", StringComparison.OrdinalIgnoreCase) ? "llama.cpp"
                       : b.Contains("ComfyUI", StringComparison.OrdinalIgnoreCase) ? "ComfyUI" : Lang.T("models.kindOther");
            string? name = Regex.Match(b, @"(?m)^\s{4}name:\s*(.+?)\s*$") is { Success: true } n ? n.Groups[1].Value.Trim('"') : null;
            var gguf = Regex.Matches(b, @"(?:-m|--model|--mmproj)\s+(\S+\.gguf)").Select(m => LlamaModels.RelOfCmd(m.Groups[1].Value)).ToList();   // relativ zum Modellordner
            list.Add(new Model(header.Groups[1].Value.Trim().Trim('"'), name, kind, preset.Success ? Strata.PresetName(preset) : null, gguf,
                               kind == "FastFlowLM" ? Flm.TagOf(b) : null));
            i = j - 1;
        }
        return list;
    }

    /// <summary>Modell-Eintrag samt Gruppen-Zeilen entfernen; leere Markierung "vom Local AI Manager" fällt mit weg.</summary>
    public static void Remove(string id) => Remove(new[] { id });

    /// <summary>Mehrere Modell-Einträge auf einmal entfernen (eine Sicherung statt einer je Eintrag).</summary>
    public static void Remove(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return;
        var lines = File.ReadAllLines(Paths.SwapConfig).ToList();
        foreach (string id in ids)
        {
            int i = lines.FindIndex(z => Regex.IsMatch(z, $@"^  ""?{Regex.Escape(id)}""?:\s*(#.*)?$"));
            if (i < 0) throw new Exception(Lang.T("core.model0IsNot", id));
            int j = BlockEnd(lines.ToArray(), i);
            // Kommentarzeilen direkt darüber (Beschreibung des Modells, Einrückung 2) und eine Leerzeile gehören dazu
            int src = i;
            while (src > 0 && lines[src - 1].StartsWith("  #", StringComparison.Ordinal) && !lines[src - 1].StartsWith("  # --- ", StringComparison.Ordinal)) src--;
            if (src > 0 && lines[src - 1].Trim().Length == 0) src--;
            lines.RemoveRange(src, j - src);

            lines.RemoveAll(z => Regex.IsMatch(z, $@"^\s{{6,}}-\s+""?{Regex.Escape(id)}""?\s*(#.*)?$"));
        }

        // Markierung ohne Modelle darunter entfernen
        for (int k = lines.Count - 1; k >= 0; k--)
        {
            if (!lines[k].StartsWith("  # --- vom Local AI Manager", StringComparison.Ordinal)) continue;
            int n = k + 1;
            while (n < lines.Count && lines[n].Trim().Length == 0) n++;
            bool empty = n >= lines.Count || !Regex.IsMatch(lines[n], "^  [^\\s#]");
            if (empty)
            {
                lines.RemoveAt(k);
                if (k > 0 && k <= lines.Count && lines[k - 1].Trim().Length == 0) lines.RemoveAt(k - 1);
            }
        }
        Save(lines);
        ManagerLog.Event($"config.yaml: entfernt {string.Join(", ", ids)}");
    }

    private static int BlockEnd(string[] lines, int header)
    {
        int j = header + 1;
        while (j < lines.Length && (lines[j].Trim().Length == 0 || lines[j].Length - lines[j].TrimStart(' ').Length > 2)) j++;
        // Leerzeilen am Ende gehören zum Abstand, nicht zum Block
        while (j > header + 1 && lines[j - 1].Trim().Length == 0) j--;
        return j;
    }

    /// <summary>
    /// Jedes Modell heißt „[Engine] …“ – „[llama.cpp] “, „[Strata] “, „[exllamav3] “, „[FLM-NPU] “ oder „[FLM-GPU] “ –, damit man
    /// im Manager, im Chat und in VS Code sofort sieht, woher es kommt; llama.cpp dazu „[CPU] “ bzw. „[GPU] “ nach dem cmd.
    /// Fehlende oder alte Vorsätze („[NPU] “) werden ersetzt.
    /// Gibt die Zahl der geänderten Namen zurück.
    /// </summary>
    public static int AdjustPrefixes()
    {
        if (!File.Exists(Paths.SwapConfig)) return 0;
        var kinds = Models().Where(m => ModelBlock.Prefix(m.PrefixKind) != null).ToDictionary(m => m.Id, m => m.PrefixKind);
        if (kinds.Count == 0) return 0;
        var lines = File.ReadAllLines(Paths.SwapConfig).ToList();
        int changed = 0;
        foreach (var (id, kind) in kinds)
        {
            int k = HeaderRow(lines, id);
            if (k < 0) continue;
            int end = BlockEnd(lines.ToArray(), k);
            int nameRow = -1;
            for (int i = k + 1; i < end; i++) if (Regex.IsMatch(lines[i], @"^    name:")) { nameRow = i; break; }
            string old = nameRow >= 0 ? ModelBlock.ReadName(lines.GetRange(k, end - k)) : id;
            string updated = ModelBlock.WithPrefix(kind, old, kind == "llama.cpp" ? ModelBlock.RunsOnCpu(lines.GetRange(k, end - k)) : null);
            if (nameRow >= 0 && updated == old) continue;
            string line = "    name: " + LlamaSettings.YamlText(updated);
            if (nameRow >= 0) lines[nameRow] = line; else lines.Insert(k + 1, line);
            changed++;
        }
        if (changed > 0) Save(lines);
        return changed;
    }

    /// <summary>Mehrere Blöcke auf einmal ersetzen (eine Sicherung); Gruppe je Modell: null = bleibt, sonst genau diese.</summary>
    public static void ReplaceBlocks(IReadOnlyList<(string Id, List<string> Lines, string? Group)> blocks)
    {
        if (blocks.Count == 0) return;
        var lines = File.ReadAllLines(Paths.SwapConfig).ToList();
        foreach (var (id, updated, groupName) in blocks)
        {
            int i = HeaderRow(lines, id);
            if (i < 0) throw new Exception(Lang.T("core.model0IsNot", id));
            int j = BlockEnd(lines.ToArray(), i);
            lines.RemoveRange(i, j - i);
            lines.InsertRange(i, updated);
            if (groupName != null && GroupOf(lines, id) != groupName)
            {
                lines.RemoveAll(z => Regex.IsMatch(z, $@"^\s{{6,}}-\s+""?{Regex.Escape(id)}""?\s*(#.*)?$"));
                InGroup(lines, new[] { id }, groupName);
            }
        }
        Save(lines);
    }

    /// <summary>Neuen Block (Alias) direkt hinter den Block von afterId setzen und in dieselbe Gruppe eintragen.</summary>
    public static void InsertAfter(string afterId, string id, List<string> block)
    {
        var lines = File.ReadAllLines(Paths.SwapConfig).ToList();
        int i = HeaderRow(lines, afterId);
        if (i < 0) throw new Exception(Lang.T("core.model0IsNot", afterId));
        if (HeaderRow(lines, id) >= 0) throw new Exception(Lang.T("core.theId0Already", id));
        string? groupName = GroupOf(lines, afterId);
        int j = BlockEnd(lines.ToArray(), i);
        var insert = new List<string> { "" };
        insert.AddRange(block);
        lines.InsertRange(j, insert);
        if (groupName != null) InGroup(lines, new[] { id }, groupName);
        Save(lines);
    }

    /// <summary>IDs der Aliase eines Modells (Kopfzeile „# Alias von id“).</summary>
    public static List<string> AliasesOf(string id)
    {
        var lines = File.ReadAllLines(Paths.SwapConfig);
        var list = new List<string>();
        foreach (Model m in Models())
        {
            int k = HeaderRow(lines, m.Id);
            if (k >= 0 && ModelBlock.AliasOf(new[] { lines[k] }) == id) list.Add(m.Id);
        }
        return list;
    }

    /// <summary>Sicherungen von config.yaml – in Data\Backup\config (nie im Repo: config.yaml kann den API-Key enthalten).</summary>
    public static string BackupFolder => Path.Combine(Paths.Root, "Data", "Backup", "config");

    /// <summary>Ganzen Text schreiben (mit Sicherung wie <see cref="Save"/>).</summary>
    public static void SaveText(string text)
    {
        List<string> lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);   // letzter Zeilenumbruch
        Save(lines);
    }

    /// <summary>Sicherung anlegen, schreiben, nur die letzten 10 Sicherungen behalten.</summary>
    private static void Save(List<string> lines)
    {
        string file = Paths.SwapConfig;
        Directory.CreateDirectory(BackupFolder);
        File.Copy(file, Path.Combine(BackupFolder, "config.yaml.bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")), true);
        File.WriteAllLines(file, lines, new UTF8Encoding(false));
        try
        {
            foreach (string old in Directory.GetFiles(BackupFolder, "config.yaml.bak-*").OrderByDescending(f => f).Skip(10))
                File.Delete(old);
        }
        catch { }
    }
}
