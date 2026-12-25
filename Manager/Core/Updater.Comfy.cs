using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Python-Pakete von ComfyUI prüfen. Das Update holt zuerst den neuen Programmcode und danach die Pakete. Wird das Fenster
/// dazwischen geschlossen, nennt comfyui_version.py schon die neue Version, die Pakete sind aber alt (belegt 25.12.2026).
/// Darum vergleicht der Manager zusätzlich requirements.txt mit den installierten Paketen (*.dist-info).
/// </summary>
internal sealed partial class Updater
{
    /// <summary>Exitcode, wenn der Nutzer ein Konsolenfenster schließt oder Strg+C drückt (STATUS_CONTROL_C_EXIT).</summary>
    private const int WindowClosed = unchecked((int)0xC000013A);

    private const int MaxPackageLines = 12;

    /// <summary>Fehlende oder zu alte Pakete; null = alles passt oder nicht prüfbar.</summary>
    private static UpdateRest? CheckComfyPackages()
    {
        try
        {
            string requirements = Path.Combine(Paths.ComfyUI, "ComfyUI", "requirements.txt");
            string[] sites = OperatingSystem.IsWindows()
                ? new[] { Path.Combine(Paths.ComfyUI, "python_embeded", "Lib", "site-packages") }
                : Directory.GetDirectories(Path.Combine(Paths.ComfyUI, "venv", "lib"), "python*").Select(p => Path.Combine(p, "site-packages")).ToArray();
            sites = sites.Where(Directory.Exists).ToArray();
            if (!File.Exists(requirements) || sites.Length == 0) return null;
            var folders = sites.SelectMany(s => Directory.GetDirectories(s, "*.dist-info")).Select(d => Path.GetFileName(d)!);
            // Pakete der Rezepte: nur, ob sie da sind (andere Knoten dürfen eine andere Version mitbringen)
            var recipe = ("matplotlib " + DetectPackages).Split(' ').Select(p => p.Split("==")[0]);
            List<string> wrong = PackageDifferences(File.ReadAllLines(requirements).Concat(recipe), folders);
            if (wrong.Count == 0) return null;
            ManagerLog.Write("ComfyUI-Pakete passen nicht zur Version: " + string.Join(", ", wrong));
            return new UpdateRest(string.Join("\n", wrong.Take(MaxPackageLines))
                                  + (wrong.Count > MaxPackageLines ? Lang.T("update.nAnd0More", wrong.Count - MaxPackageLines) : ""));
        }
        catch (Exception ex)
        {
            ManagerLog.Write("ComfyUI-Pakete nicht geprüft: " + ex.Message);
            return null;
        }
    }

    /// <summary>Zeilen „Paket: installiert → verlangt“ für alles, was fehlt oder nicht passt. folders = Namen der *.dist-info-Ordner.</summary>
    internal static List<string> PackageDifferences(IEnumerable<string> requirements, IEnumerable<string> folders)
    {
        ILookup<string, string> installed = folders
            .Select(f => Regex.Match(f, @"^(.+)-([^-]+)\.dist-info$")).Where(m => m.Success)
            .ToLookup(m => PackageKey(m.Groups[1].Value), m => m.Groups[2].Value);
        var result = new List<string>();
        foreach (string raw in requirements)
        {
            string line = raw.Split('#')[0].Trim();
            // Zeilen mit Bedingung („; python_version …“), Optionen (-r, --index-url) und Adressen nicht beurteilen
            if (line.Length == 0 || line.StartsWith('-') || line.Contains(';') || line.Contains('@')) continue;
            Match m = Regex.Match(line, @"^([A-Za-z0-9._-]+)\s*(?:\[[^\]]*\])?\s*(.*)$");
            if (!m.Success) continue;
            string name = m.Groups[1].Value, wanted = m.Groups[2].Value.Trim();
            List<string> have = installed[PackageKey(name)].ToList();
            if (have.Count == 0) result.Add($"{name}: {Lang.T("update.packageMissing")}" + (wanted.Length > 0 ? " → " + wanted : ""));
            else if (!have.Any(v => Satisfies(v, wanted))) result.Add($"{name}: {have[0]} → {Regex.Replace(wanted, @"^==\s*", "")}");
        }
        return result;
    }

    /// <summary>Paketnamen gelten unabhängig von Groß-/Kleinschreibung und von „-“, „_“, „.“ als gleich.</summary>
    private static string PackageKey(string name) => Regex.Replace(name, "[-_.]+", "_").ToLowerInvariant();

    /// <summary>Passt die Version zu „==1.2“, „&gt;=1.2“, „~=1.2“ usw. (auch mehrere mit Komma)? Unbekannte Angaben gelten als passend.</summary>
    private static bool Satisfies(string version, string wanted)
    {
        string v = version.Split('+')[0];   // „2.14.1+cu130“: der Zusatz zählt nicht
        foreach (string part in wanted.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            Match m = Regex.Match(part, @"^(==|>=|<=|~=|>|<)\s*(\d+(?:\.\d+)*)$");
            if (!m.Success) continue;
            string w = m.Groups[2].Value;
            int c = Compare(v, w);
            bool ok = m.Groups[1].Value switch
            {
                "==" => c == 0, ">=" => c >= 0, "<=" => c <= 0, ">" => c > 0, "<" => c < 0,
                // ~=2.1 heißt: ab 2.1, aber noch 2.x
                _ => c >= 0 && (v + ".").StartsWith(w.Contains('.') ? w[..(w.LastIndexOf('.') + 1)] : w + ".", StringComparison.Ordinal),
            };
            if (!ok) return false;
        }
        return true;
    }
}
