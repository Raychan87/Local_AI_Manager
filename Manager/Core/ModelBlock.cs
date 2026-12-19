using System.Globalization;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Teile eines Modell-Blocks in config.yaml, die für alle Engines gleich sind: Name mit festem Präfix („[llama.cpp] …“),
/// ttl, metadata.vision, die Anfrage-Parameter unter filters.setParams und die Kennung eines Alias (Kommentar der Kopfzeile).
/// Ein Block sind die Zeilen ab „  id:“; Schlüssel des Modells stehen mit 4 Leerzeichen Einrückung.
/// </summary>
internal static class ModelBlock
{
    // ------------------------------------------------------------------ Präfix im Namen

    /// <summary>Fester Vorsatz des Namens je Engine, z. B. „[Strata] “; null = Engine ohne Präfix (ComfyUI, andere).</summary>
    public static string? Prefix(string kind) => kind switch
    {
        "llama.cpp" => "[llama.cpp] ",
        "Strata" => "[Strata] ",
        "exllamav3" => "[exllamav3] ",
        "FastFlowLM" => "[FLM-NPU] ",
        "FastFlowLM-GPU" => "[FLM-GPU] ",   // nur für den Vorsatz; die Art bleibt sonst „FastFlowLM“ (Flm.PrefixKind)
        "Basalt" => "[Basalt] ",
        _ => null,
    };

    /// <summary>
    /// Name ohne Präfix: entfernt „[Strata] “, „[llama.cpp] “, „[exllamav3] “, „[FLM-NPU] “, „[FLM-GPU] “, „[Basalt] “ bzw. das
    /// alte „[NPU] “, dazu den Ort „[CPU] “/„[GPU] “ dahinter (nur llama.cpp).
    /// </summary>
    public static string WithoutPrefix(string name) =>
        Regex.Replace(name.Trim(), @"^\[(?:Strata|llama\.cpp|exllamav3|FLM-NPU|FLM-GPU|Basalt|NPU)\]\s*(?:\[(?:CPU|GPU)\]\s*)?", "", RegexOptions.IgnoreCase).Trim();

    /// <summary>
    /// Name mit dem Präfix der Engine (aus einem Namen mit oder ohne Präfix). llama.cpp bekommt dahinter den Ort, z. B.
    /// „[llama.cpp] [CPU] …“ (Wunsch des Nutzers 19.12.2026; „Gemischt“ zählt als GPU). Ohne <paramref name="cpu"/> bleibt
    /// ein vorhandener Ort stehen.
    /// </summary>
    public static string WithPrefix(string kind, string name, bool? cpu = null)
    {
        if (Prefix(kind) is not string p) return name.Trim();
        if (kind == "llama.cpp")
        {
            cpu ??= Regex.Match(name.Trim(), @"^(?:\[llama\.cpp\]\s*)?\[(CPU|GPU)\]", RegexOptions.IgnoreCase) is { Success: true } m
                ? m.Groups[1].Value.Equals("CPU", StringComparison.OrdinalIgnoreCase) : null;
            if (cpu != null) p += cpu.Value ? "[CPU] " : "[GPU] ";
        }
        return p + WithoutPrefix(name);
    }

    /// <summary>llama.cpp-Block läuft nur auf der CPU (cmd mit „--device none“, so schreibt es die Platzierung „CPU“).</summary>
    public static bool RunsOnCpu(IReadOnlyList<string> block) => block.Any(z => z.Contains("--device none", StringComparison.Ordinal));

    // ------------------------------------------------------------------ name, ttl, metadata.vision

    private static int Indent(string z) => z.Length - z.TrimStart(' ').Length;

    /// <summary>Ende (exklusiv) eines Unterabschnitts, der in Zeile from mit Einrückung indent beginnt.</summary>
    private static int SectionEnd(IReadOnlyList<string> b, int from, int indent)
    {
        int end = from + 1;
        while (end < b.Count && (b[end].Trim().Length == 0 || Indent(b[end]) > indent)) end++;
        while (end > from + 1 && b[end - 1].Trim().Length == 0) end--;
        return end;
    }

    /// <summary>name, ttl, metadata.vision und (wenn angegeben) metadata.video/audio im Block setzen; alles andere bleibt.</summary>
    public static void SetCommon(List<string> b, string name, int ttl, bool vision, bool? video = null, bool? audio = null)
    {
        if (video != null || !vision) SetFlag(b, "video", vision && video == true);
        if (audio != null) SetFlag(b, "audio", audio == true);
        int n = b.FindIndex(1, z => Regex.IsMatch(z, @"^    name:"));
        string nameLine = "    name: " + LlamaSettings.YamlText(name.Trim());
        if (n >= 0) b[n] = nameLine; else b.Insert(1, nameLine);

        string ttlLine = $"    ttl: {ttl}".PadRight(27) + (ttl == 0 ? "# bleibt geladen" : $"# {ttl / 60} Minuten ohne Anfrage -> Speicher frei");
        int t = b.FindIndex(1, z => Regex.IsMatch(z, @"^    ttl:"));
        if (t >= 0) b[t] = ttlLine;
        else
        {
            int c = b.FindIndex(1, z => Regex.IsMatch(z, @"^    cmd:"));
            b.Insert(c >= 0 ? SectionEnd(b, c, 4) : b.Count, ttlLine);
        }

        int m = b.FindIndex(1, z => Regex.IsMatch(z, @"^    metadata:"));
        if (m >= 0)
        {
            int end = SectionEnd(b, m, 4);
            int v = b.FindIndex(m + 1, end - m - 1, z => Regex.IsMatch(z, @"^      vision:"));
            if (vision)
            {
                if (v >= 0) b[v] = "      vision: true"; else b.Insert(m + 1, "      vision: true");
            }
            else if (v >= 0)
            {
                b.RemoveAt(v);
                end--;
                bool empty = Enumerable.Range(m + 1, Math.Max(0, end - m - 1)).All(k => b[k].Trim().Length == 0 || b[k].TrimStart().StartsWith('#'));
                if (empty) b.RemoveRange(m, end - m);
            }
        }
        else if (vision)
        {
            // vor filters (falls vorhanden), sonst ans Ende
            int f = b.FindIndex(1, z => Regex.IsMatch(z, @"^    filters:"));
            b.InsertRange(f >= 0 ? f : b.Count, new[] { "    metadata:              # für den Local AI Chat: was das Modell versteht", "      vision: true" });
        }
    }

    public static string ReadName(IReadOnlyList<string> block) =>
        Regex.Match(string.Join("\n", block), @"(?m)^    name:\s*(.+?)\s*$") is { Success: true } n ? Unquote(Regex.Replace(n.Groups[1].Value, @"\s+#.*$", "")) : "";

    public static int ReadTtl(IReadOnlyList<string> block) =>
        Regex.Match(string.Join("\n", block), @"(?m)^    ttl:\s*(-?\d+)") is { Success: true } t ? int.Parse(t.Groups[1].Value) : 0;

    public static bool ReadVision(IReadOnlyList<string> block) =>
        Regex.IsMatch(string.Join("\n", block), @"(?m)^      vision:\s*true");

    /// <summary>metadata.video: Modell versteht Videos (der Chat schickt dann Animationen als Video statt 12 Einzelbildern).</summary>
    public static bool ReadVideo(IReadOnlyList<string> block) =>
        Regex.IsMatch(string.Join("\n", block), @"(?m)^      video:\s*true");

    /// <summary>metadata.audio: Modell versteht Ton.</summary>
    public static bool ReadAudio(IReadOnlyList<string> block) =>
        Regex.IsMatch(string.Join("\n", block), @"(?m)^      audio:\s*true");

    /// <summary>Zeile „video: true“ bzw. „audio: true“ unter metadata setzen oder entfernen; leeres metadata fällt weg.</summary>
    private static void SetFlag(List<string> b, string key, bool on)
    {
        int m = b.FindIndex(1, z => Regex.IsMatch(z, @"^    metadata:"));
        if (m < 0)
        {
            if (!on) return;
            int f = b.FindIndex(1, z => Regex.IsMatch(z, @"^    filters:"));
            b.InsertRange(f >= 0 ? f : b.Count, new[] { "    metadata:              # für den Local AI Chat: was das Modell versteht" });
            m = b.FindIndex(1, z => Regex.IsMatch(z, @"^    metadata:"));
        }
        int end = SectionEnd(b, m, 4);
        int v = b.FindIndex(m + 1, end - m - 1, z => z.StartsWith($"      {key}:", StringComparison.Ordinal));
        if (on) { if (v >= 0) b[v] = $"      {key}: true"; else b.Insert(end, $"      {key}: true"); }
        else if (v >= 0)
        {
            b.RemoveAt(v);
            end--;
            if (Enumerable.Range(m + 1, Math.Max(0, end - m - 1)).All(k => b[k].Trim().Length == 0 || b[k].TrimStart().StartsWith('#')))
                b.RemoveRange(m, end - m);
        }
    }

    private static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'') return s[1..^1].Replace("''", "'");
        return s;
    }

    // ------------------------------------------------------------------ filters.setParams

    /// <summary>
    /// Anfrage-Parameter aus filters.setParams, verschachtelte Schlüssel mit Punkt (chat_template_kwargs.enable_thinking).
    /// Werte ohne Anführungszeichen, in der Reihenfolge der Datei.
    /// </summary>
    public static List<KeyValuePair<string, string>> ReadParams(IReadOnlyList<string> block)
    {
        var list = new List<KeyValuePair<string, string>>();
        int f = FindIndex(block, 1, @"^    filters:\s*(#.*)?$");
        if (f < 0) return list;
        int fEnd = SectionEnd(block, f, 4);
        int s = FindIndex(block, f + 1, @"^      setParams:\s*(#.*)?$", fEnd);
        if (s < 0) return list;
        int sEnd = SectionEnd(block, s, 6);
        string? parent = null;
        for (int i = s + 1; i < sEnd; i++)
        {
            string z = block[i];
            if (z.Trim().Length == 0 || z.TrimStart().StartsWith('#')) continue;
            Match m = Regex.Match(z, @"^(\s+)(""[^""]+""|'[^']+'|[^\s:#][^:]*?):\s*(.*?)\s*$");
            if (!m.Success) continue;
            int indent = m.Groups[1].Length;
            string key = Unquote(m.Groups[2].Value);
            string value = StripComment(m.Groups[3].Value);
            if (indent <= 8)
            {
                if (value.Length == 0) { parent = key; continue; }
                parent = null;
                list.Add(new(key, Unquote(value)));
            }
            else if (parent != null && value.Length > 0)
                list.Add(new(parent + "." + key, Unquote(value)));
        }
        return list;
    }

    /// <summary>Kommentar am Zeilenende entfernen (nicht innerhalb von Anführungszeichen).</summary>
    private static string StripComment(string v)
    {
        bool inD = false, inS = false;
        for (int i = 0; i < v.Length; i++)
        {
            char c = v[i];
            if (c == '"' && !inS) inD = !inD;
            else if (c == '\'' && !inD) inS = !inS;
            else if (c == '#' && !inD && !inS && (i == 0 || char.IsWhiteSpace(v[i - 1]))) return v[..i].TrimEnd();
        }
        return v.Trim();
    }

    private static int FindIndex(IReadOnlyList<string> b, int from, string pattern, int until = -1)
    {
        int end = until < 0 ? b.Count : until;
        for (int i = from; i < end; i++) if (Regex.IsMatch(b[i], pattern)) return i;
        return -1;
    }

    /// <summary>filters.setParams durch diese Parameter ersetzen (leer = entfernen). Andere Filter (stripParams …) bleiben.</summary>
    public static void SetParams(List<string> b, IReadOnlyList<KeyValuePair<string, string>> parameters)
    {
        int f = FindIndex(b, 1, @"^    filters:\s*(#.*)?$");
        if (f >= 0)
        {
            int fEnd = SectionEnd(b, f, 4);
            int s = FindIndex(b, f + 1, @"^      setParams:\s*(#.*)?$", fEnd);
            if (s >= 0) b.RemoveRange(s, SectionEnd(b, s, 6) - s);
            fEnd = SectionEnd(b, f, 4);
            bool empty = Enumerable.Range(f + 1, Math.Max(0, fEnd - f - 1)).All(k => b[k].Trim().Length == 0 || b[k].TrimStart().StartsWith('#'));
            if (empty) { b.RemoveRange(f, fEnd - f); f = -1; }
        }
        if (parameters.Count == 0) return;

        var lines = new List<string> { "      setParams:          # gilt für jede Anfrage (Chat, VS Code, API) – im Modelle-Fenster einstellen" };
        // flach zuerst, verschachtelte (a.b) gruppiert darunter
        foreach (var (key, value) in parameters.Where(p => !p.Key.Contains('.')))
            lines.Add($"        {YamlKey(key)}: {YamlValue(value)}");
        foreach (var group in parameters.Where(p => p.Key.Contains('.')).GroupBy(p => p.Key[..p.Key.IndexOf('.')]))
        {
            lines.Add($"        {YamlKey(group.Key)}:");
            foreach (var (key, value) in group) lines.Add($"          {YamlKey(key[(key.IndexOf('.') + 1)..])}: {YamlValue(value)}");
        }
        if (f >= 0) b.InsertRange(f + 1, lines);
        else
        {
            b.Add("    filters:");
            b.AddRange(lines);
        }
    }

    private static string YamlKey(string k) => Regex.IsMatch(k, @"^[A-Za-z0-9_\-]+$") ? k : "\"" + k.Replace("\"", "\\\"") + "\"";

    /// <summary>Zahl, true/false, null, Liste/Objekt in JSON-Form bleiben roh; alles andere als Text.</summary>
    public static string YamlValue(string v)
    {
        string t = v.Trim();
        if (t is "true" or "false" or "null") return t;
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _) && !t.StartsWith('+') && !t.EndsWith('.')) return t;
        if ((t.StartsWith('[') && t.EndsWith(']')) || (t.StartsWith('{') && t.EndsWith('}'))) return t;
        return "\"" + t.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    // ------------------------------------------------------------------ Alias

    /// <summary>ID des Grundmodells, wenn der Block ein Alias ist (Kopfzeile „# Alias von &lt;id&gt; …“), sonst null.</summary>
    public static string? AliasOf(IReadOnlyList<string> block) =>
        block.Count > 0 && Regex.Match(block[0], @"#\s*Alias von\s+([^\s,()]+)") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>
    /// Alias anlegen: Kopie des Grundmodell-Blocks mit neuer ID und neuem Namen; die Kopfzeile nennt das Grundmodell
    /// (und behält die Herkunft „von besitzer/repo“). Steht direkt unter dem Grundmodell und in derselben Gruppe.
    /// </summary>
    public static List<string> AliasBlock(IReadOnlyList<string> baseBlock, string baseId, string id, string name)
    {
        string old = baseBlock[0];
        int hash = old.IndexOf('#');
        string rest = hash >= 0 ? old[(hash + 1)..].Trim() : "";
        rest = Regex.Replace(rest, @"^Alias von\s+[^\s,()]+\s*(–\s*)?,?\s*", "");   // Alias eines Alias: nur das Grundmodell nennen
        rest = Regex.Replace(rest, @",?\s*(hinzugefügt|übernommen|angelegt) am \d\d\.\d\d\.\d{4}\s*$", "");
        // „– … von besitzer/repo,“: die Herkunft bleibt so lesbar wie beim Grundmodell (LlamaSettings.Origin)
        var b = new List<string> { $"  {id}:   # Alias von {baseId}" + (rest.Length > 0 ? $" – {rest}" : "") + $", angelegt am {DateTime.Now:dd.MM.yyyy}" };
        b.AddRange(baseBlock.Skip(1));
        int n = b.FindIndex(1, z => Regex.IsMatch(z, @"^    name:"));
        string nameLine = "    name: " + LlamaSettings.YamlText(name.Trim());
        if (n >= 0) b[n] = nameLine; else b.Insert(1, nameLine);
        return b;
    }
}
