using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Modell-Einträge für VS Code (chatLanguageModels.json → "models") aus config.yaml: alle llama.cpp-, Strata- und exllamav3-Modelle
/// samt Zweitnamen (aliases). Wird bei jedem Öffnen neu erzeugt und nirgends gespeichert; der API-Key steht nicht darin.
/// </summary>
internal static class VsCodeConfig
{
    private const int FallbackContext = 32768, MaxOutput = 32768;

    internal sealed record Entry(string Id, string Name, bool Vision, int Context, bool ContextKnown);

    /// <summary>Einträge lesen; vorher die Strata-Presets holen (Kontext der Modelle ohne eigenes -Context).</summary>
    public static async Task<List<Entry>> ReadAsync()
    {
        await Strata.ReadAsync();
        return Read();
    }

    private static List<Entry> Read()
    {
        var list = new List<Entry>();
        string[] lines = File.ReadAllLines(Paths.SwapConfig);
        foreach (ConfigFile.Model m in ConfigFile.Models())
        {
            if (m.Kind is not ("llama.cpp" or "Strata" or "exllamav3" or "FastFlowLM" or "Basalt")) continue;
            List<string> block = Block(lines, m.Id);
            string text = string.Join("\n", block.Where(z => !z.TrimStart().StartsWith('#')));
            bool vision = Regex.IsMatch(text, @"(?m)^      vision:\s*true");
            int? context = Context(text, m);
            // Name wie im Manager und im Chat: mit Präfix der Engine („[Strata] …“)
            string name = ModelBlock.WithPrefix(m.PrefixKind, m.Name ?? m.Id);
            Entry Make(string id, string? variant) => new(id, variant == null ? name : $"{name} ({variant})",
                                                         vision, context ?? FallbackContext, context != null);
            list.Add(Make(m.Id, null));
            // llama-swap-Zweitnamen (von Hand eingetragen): "x-high" → "… (high)". Aliase des Managers sind eigene Einträge.
            foreach (string alias in Aliases(block))
                list.Add(Make(alias, alias.Split('-')[^1]));
        }
        return list;
    }

    /// <summary>Zeilen unter "  &lt;id&gt;:" bis zum nächsten Eintrag.</summary>
    private static List<string> Block(string[] lines, string id)
    {
        var block = new List<string>();
        int i = Array.FindIndex(lines, z => Regex.IsMatch(z, $@"^  ""?{Regex.Escape(id)}""?:\s*(#.*)?$"));
        for (int k = i + 1; i >= 0 && k < lines.Length; k++)
        {
            if (lines[k].Trim().Length > 0 && lines[k].Length - lines[k].TrimStart(' ').Length <= 2) break;
            block.Add(lines[k]);
        }
        return block;
    }

    private static IEnumerable<string> Aliases(List<string> block)
    {
        int i = block.FindIndex(z => Regex.IsMatch(z, @"^    aliases:"));
        for (int k = i + 1; i >= 0 && k < block.Count; k++)
        {
            Match m = Regex.Match(block[k], @"^\s{6,}-\s+[""']?([^""'#\s]+)");
            if (m.Success) yield return m.Groups[1].Value;
            else if (block[k].Trim().Length > 0 && !block[k].TrimStart().StartsWith('#')) yield break;
        }
    }

    private static int? Context(string text, ConfigFile.Model m)
    {
        if (m.Kind == "exllamav3")
            return Regex.Match(text, @"--max-seq-len\s+(\d+)") is { Success: true } x && int.Parse(x.Groups[1].Value) > 0
                ? int.Parse(x.Groups[1].Value) : null;
        if (m.Kind == "llama.cpp")
            return Regex.Match(text, @"(?<![\w-])(?:-c|--ctx-size)\s+(\d+)") is { Success: true } c && int.Parse(c.Groups[1].Value) > 0
                ? int.Parse(c.Groups[1].Value) : null;
        if (m.Kind == "FastFlowLM")
            return Regex.Match(text, @"--ctx-len[ =](\d+)") is { Success: true } f ? int.Parse(f.Groups[1].Value)
                : Flm.Find(Flm.TagOf(text))?.Context is int fc && fc > 0 ? fc : null;
        if (m.Kind == Basalt.Kind)
            return Regex.Match(text, @"--max-context[ =](\d+)") is { Success: true } bc ? int.Parse(bc.Groups[1].Value) : Basalt.DefaultContext;
        if (Regex.Match(text, @"-Context\s+""?(\d+)([kK]?)") is { Success: true } s)
            return int.Parse(s.Groups[1].Value) * (s.Groups[2].Length > 0 ? 1024 : 1);
        return Strata.Find(m.StrataPreset)?.Context is int k && k > 0 ? k : null;   // "preset": Wert aus Strata
    }

    /// <summary>Die Blöcke zum Einfügen in "models": [ … ]. Ausgabe = ¼ des Kontexts (höchstens 32768), Eingabe = Rest.</summary>
    public static string Build(IReadOnlyList<Entry> entries, string host)
    {
        static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var text = new StringBuilder();
        for (int i = 0; i < entries.Count; i++)
        {
            Entry e = entries[i];
            int output = Math.Min(e.Context / 4, MaxOutput);
            text.Append("{\n")
                .Append($"\t\"id\": {Q(e.Id)},\n")
                .Append($"\t\"name\": {Q(e.Name)},\n")
                .Append($"\t\"url\": {Q($"http://{host}:{SwapClient.Port}/v1")},\n")
                .Append("\t\"toolCalling\": true,\n")
                .Append($"\t\"vision\": {(e.Vision ? "true" : "false")},\n")
                .Append($"\t\"maxInputTokens\": {e.Context - output},\n")
                .Append($"\t\"maxOutputTokens\": {output}\n")
                .Append(i < entries.Count - 1 ? "},\n" : "}");
        }
        return text.ToString().Replace("\n", Environment.NewLine);
    }

    /// <summary>Hinweis zu Modellen, deren Kontext nicht ermittelt werden konnte (leer = alle bekannt).</summary>
    public static string Note(IReadOnlyList<Entry> entries)
    {
        var unknown = entries.Where(e => !e.ContextKnown).Select(e => e.Id).ToList();
        return unknown.Count == 0 ? "" : Lang.T("vscode.contextUnknownCalculatedWith", FallbackContext) + string.Join(", ", unknown);
    }

    /// <summary>IPv4-Adresse dieses PCs im Netzwerk (Adapter mit Gateway), sonst der Rechnername.</summary>
    public static string NetworkAddress()
    {
        foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            IPInterfaceProperties p = n.GetIPProperties();
            if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0")) continue;
            var address = p.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            if (address != null) return address.Address.ToString();
        }
        return Environment.MachineName;
    }
}
