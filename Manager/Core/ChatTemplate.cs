using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Denkmodus laut Chat-Vorlage. Levels = gültige Werte für reasoning_effort (sortiert), Default = Stufe ohne Angabe,
/// Switch = Vorlage kennt enable_thinking, Thinks = Modell denkt überhaupt, Known = Vorlage war lesbar.
/// </summary>
internal sealed record ThinkingInfo(IReadOnlyList<string> Levels, string? Default, bool Switch, bool Thinks, bool Known)
{
    public static readonly ThinkingInfo Unknown = new(Array.Empty<string>(), null, false, false, false);

    /// <summary>Stufe, die „aus“ bedeutet (off/none), falls die Vorlage eine hat.</summary>
    public string? OffLevel => Levels.FirstOrDefault(l => l is "off" or "none");
}

/// <summary>
/// Chat-Vorlage (Jinja) eines Modells finden und auswerten: welche Denkstufen es gibt. Ein falscher Wert für reasoning_effort
/// lässt manche Vorlagen mit einer Ausnahme abbrechen – deshalb bietet das Modellfenster nur an, was in der Vorlage steht.
/// Quellen: GGUF-Kopf (tokenizer.chat_template), EXL3-Ordner (chat_template.jinja / tokenizer_config.json), Strata-Pack.
/// </summary>
internal static class ChatTemplate
{
    private static readonly string[] Order = { "none", "off", "minimal", "low", "medium", "high", "xhigh", "max" };

    public static ThinkingInfo Analyze(string? tpl)
    {
        if (string.IsNullOrWhiteSpace(tpl)) return ThinkingInfo.Unknown;
        var levels = new List<string>();
        void Add(string s) { if (Regex.IsMatch(s, "^[a-z][a-z0-9_-]{0,15}$") && !levels.Contains(s)) levels.Add(s); }

        // effort_map = {"none": 0.0, "low": 0.2, …} – Schlüssel sind die Stufen, Werte für die Zahl-Vorgabe unten
        var numbers = new Dictionary<string, double>();
        foreach (Match m in Regex.Matches(tpl, @"\w*effort\w*\s*=\s*\{([^}]*)\}"))
            foreach (Match k in Regex.Matches(m.Groups[1].Value, @"[""'](\w+)[""']\s*:\s*([\d.]+)?"))
            {
                Add(k.Groups[1].Value);
                if (double.TryParse(k.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) numbers.TryAdd(k.Groups[1].Value, d);
            }
        // reasoning_effort not in ('xhigh', 'medium', 'low')
        foreach (Match m in Regex.Matches(tpl, @"\w*effort\w*\s+(?:not\s+)?in\s*[\(\[]([^\)\]]*)[\)\]]"))
            foreach (Match k in Regex.Matches(m.Groups[1].Value, @"[""'](\w+)[""']")) Add(k.Groups[1].Value);
        // reasoning_effort == 'high'
        foreach (Match m in Regex.Matches(tpl, @"\w*effort\w*\s*==\s*[""'](\w+)[""']")) Add(m.Groups[1].Value);

        // Vorgabe: reasoning_effort|default('xhigh') oder „… if reasoning_effort is defined … else 0.9“
        string? def = null;
        if (Regex.Match(tpl, @"\w*effort\w*\s*\|\s*default\(\s*[""'](\w+)[""']") is { Success: true } d1) def = d1.Groups[1].Value;
        else if (Regex.Match(tpl, @"\w*effort\w*\s+if\s+[^%}]*?\belse\s+([""']?)([\w.]+)\1") is { Success: true } d2)
        {
            string v = d2.Groups[2].Value;
            def = double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
                ? numbers.FirstOrDefault(x => Math.Abs(x.Value - n) < 1e-6).Key
                : v;
        }
        if (def != null && !levels.Contains(def)) def = null;

        levels = levels.OrderBy(l => Array.IndexOf(Order, l) is int i and >= 0 ? i : 100).ToList();
        bool sw = tpl.Contains("enable_thinking", StringComparison.Ordinal);
        bool thinks = levels.Count > 0 || sw || tpl.Contains("<think>", StringComparison.Ordinal)
                      || tpl.Contains("reasoning_content", StringComparison.Ordinal) || tpl.Contains("thinking", StringComparison.Ordinal);
        return new ThinkingInfo(levels, def, sw, thinks, true);
    }

    /// <summary>Vorlage aus einem Modellordner (EXL3, Strata-Tokenizer): chat_template.jinja, sonst tokenizer_config.json.</summary>
    public static string? FromFolder(string? folder)
    {
        if (folder == null || !Directory.Exists(folder)) return null;
        try
        {
            string jinja = Path.Combine(folder, "chat_template.jinja");
            if (File.Exists(jinja)) return File.ReadAllText(jinja);
            string cfg = Path.Combine(folder, "tokenizer_config.json");
            if (!File.Exists(cfg) || JsonNode.Parse(File.ReadAllText(cfg))?["chat_template"] is not JsonNode t) return null;
            if (t is JsonValue v && v.TryGetValue(out string? s)) return s;
            // Liste benannter Vorlagen: „default“, sonst die erste
            if (t is JsonArray a)
                return (a.FirstOrDefault(x => x?["name"]?.GetValue<string>() == "default") ?? a.FirstOrDefault())?["template"]?.GetValue<string>();
        }
        catch { }
        return null;
    }

    /// <summary>Tokenizer-Ordner des Strata-Packs zu einem Preset (Data\Strata\packs\&lt;familie&gt;-&lt;modell&gt;\tokenizer…).</summary>
    public static IEnumerable<string> StrataFolders(StrataPreset? p)
    {
        string packs = Path.Combine(Paths.Root, "Data", "Strata", "packs");
        if (p?.Family == null || !Directory.Exists(packs)) yield break;
        string want = (p.Model == null ? p.Family : $"{p.Family}-{p.Model}").ToLowerInvariant();
        string? pack = Directory.GetDirectories(packs).FirstOrDefault(d => Path.GetFileName(d).Equals(want, StringComparison.OrdinalIgnoreCase))
                       ?? Directory.GetDirectories(packs).FirstOrDefault(d => Path.GetFileName(d).StartsWith(want, StringComparison.OrdinalIgnoreCase));
        if (pack == null) yield break;
        foreach (string sub in new[] { "tokenizer-hf", "tokenizer", "tokenizer-export" })
            if (Directory.Exists(Path.Combine(pack, sub))) yield return Path.Combine(pack, sub);
    }

    public static string? FromStrata(StrataPreset? p) => StrataFolders(p).Select(FromFolder).FirstOrDefault(t => t != null);
}
