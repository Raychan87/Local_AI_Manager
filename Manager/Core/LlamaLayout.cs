using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Einmaliger Umzug der llama.cpp-Modelle in die neue Ablage (Entscheidung des Nutzers 08.12.2026):
/// vorher lose in Data\Models (Makro „modelle“ = Data/Models), jetzt Data\Models\llama.cpp\&lt;Modell&gt;\ mit Modell,
/// allen Teilen und mmproj. Die Pfade in config.yaml werden angepasst (vorher Sicherung), das Makro umgestellt.
/// Hat der Nutzer das Makro selbst auf einen anderen Ordner gestellt, bleibt alles, wie es ist.
/// Läuft gerade ein llama-server, wird nichts verschoben (nächster Start).
/// </summary>
internal static class LlamaLayout
{
    private const string OldMacro = "Data/Models";

    /// <summary>Ordner in Data\Models, die zu anderen Werkzeugen gehören und nicht verschoben werden.</summary>
    private static readonly string[] Foreign = { "exl3", "flm", "llama.cpp" };

    /// <summary>Umzug nötig und möglich? Gibt den Grund zurück, warum nicht (null = nötig).</summary>
    public static string? Skip()
    {
        string? macro = LlamaModels.MacroInConfig()?.Replace('\\', '/').TrimEnd('/');
        if (macro == null) return "config.yaml ohne Makro modelle";
        if (string.Equals(macro, LlamaModels.MacroValue, StringComparison.OrdinalIgnoreCase)) return "schon umgestellt";
        if (!string.Equals(macro, OldMacro, StringComparison.OrdinalIgnoreCase)) return Lang.T("models.ownModelFolder") + macro;
        if (Process.GetProcessesByName("llama-server").Length > 0) return "llama-server läuft";
        return null;
    }

    /// <summary>
    /// Dateien verschieben, config.yaml anpassen. Gibt die Zahl der verschobenen Einträge zurück.
    /// Wirft bei Fehlern; schon Verschobenes ist dann in config.yaml noch nicht eingetragen – deshalb wird config.yaml
    /// vor dem Verschieben geschrieben und bei einem Fehler aus der Sicherung zurückgeholt.
    /// </summary>
    public static int Run(Action<string> log)
    {
        string oldRoot = Path.Combine(Paths.Root, Paths.Native(OldMacro));
        string newRoot = Path.Combine(Paths.Root, Paths.Native(LlamaModels.MacroValue));
        Directory.CreateDirectory(newRoot);

        // ---- Ordner je Datei bestimmen: Modell (-m) gibt den Ordner vor, seine mmproj kommt mit hinein
        string text = File.ReadAllText(Paths.SwapConfig);
        var folderOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // Dateiname -> Ordner
        foreach (string block in Regex.Split(text, @"(?m)^(?=  \S)"))
        {
            Match main = Regex.Match(block, @"(?:-m|--model)\s+""?\$\{modelle\}/([^/\s""]+\.gguf)");
            if (!main.Success) continue;
            string folder = LlamaModels.FolderOf(main.Groups[1].Value);
            folderOf.TryAdd(main.Groups[1].Value, folder);
            foreach (Match mm in Regex.Matches(block, @"--mmproj\s+""?\$\{modelle\}/([^/\s""]+\.gguf)"))
                folderOf.TryAdd(mm.Groups[1].Value, folder);
        }
        var loose = Directory.Exists(oldRoot) ? Directory.GetFiles(oldRoot, "*.gguf").Select(Path.GetFileName).OfType<string>().ToList() : new();
        foreach (string f in loose.Where(f => !folderOf.ContainsKey(f)))
        {
            // Teile eines Modells und nicht eingetragene mmproj: zum Modell mit dem längsten passenden Namensanfang
            string? owner = folderOf.Values.Distinct().Where(d => f.StartsWith(d, StringComparison.OrdinalIgnoreCase))
                                    .OrderByDescending(d => d.Length).FirstOrDefault();
            folderOf[f] = owner ?? LlamaModels.FolderOf(f);
        }
        var dirs = Directory.Exists(oldRoot)
            ? Directory.GetDirectories(oldRoot).Where(d => !Foreign.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                                                           && Directory.EnumerateFiles(d, "*.gguf", SearchOption.AllDirectories).Any()).ToList()
            : new();

        // ---- config.yaml: ${modelle}/datei.gguf → ${modelle}/ordner/datei.gguf, Makro umstellen (Unterordner-Pfade bleiben)
        string updated = Regex.Replace(text, @"\$\{modelle\}/([^/\s""]+\.gguf)",
            m => folderOf.TryGetValue(m.Groups[1].Value, out string? d) ? "${modelle}/" + d + "/" + m.Groups[1].Value : m.Value);
        updated = Regex.Replace(updated, @"(?m)^(\s+""?modelle""?\s*:\s*)""?Data/Models/?""?[ \t]*(?=\r?$)","${1}" + LlamaModels.MacroValue);
        ConfigFile.SaveText(updated);   // mit Sicherung in Data\Backup\config

        int moved = 0;
        try
        {
            foreach (string f in loose)
            {
                string target = Path.Combine(newRoot, folderOf[f], f);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target)) { log($"llama.cpp-Ablage: {f} gibt es schon in {folderOf[f]} – bleibt in Data\\Models"); continue; }
                File.Move(Path.Combine(oldRoot, f), target);
                moved++;
            }
            foreach (string d in dirs)
            {
                string target = Path.Combine(newRoot, Path.GetFileName(d));
                if (Directory.Exists(target)) { log($"llama.cpp-Ablage: Ordner {Path.GetFileName(d)} gibt es schon – bleibt in Data\\Models"); continue; }
                Directory.Move(d, target);
                moved++;
            }
        }
        catch
        {
            // Zurück: verschobene Dateien wieder an den alten Platz, config.yaml aus der Sicherung
            foreach (string f in loose)
            {
                string target = Path.Combine(newRoot, folderOf[f], f);
                try { if (File.Exists(target) && !File.Exists(Path.Combine(oldRoot, f))) File.Move(target, Path.Combine(oldRoot, f)); } catch { }
            }
            foreach (string d in dirs)
            {
                string target = Path.Combine(newRoot, Path.GetFileName(d));
                try { if (Directory.Exists(target) && !Directory.Exists(d)) Directory.Move(target, d); } catch { }
            }
            File.WriteAllText(Paths.SwapConfig, text);   // alter Inhalt, unverändert
            throw;
        }

        // Hinweisdatei im alten Ordner anpassen
        try
        {
            File.WriteAllText(Path.Combine(oldRoot, "LIESMICH.txt"),
                "Modelle der Werkzeuge, je Werkzeug ein Ordner:\r\n"
                + "  llama.cpp\\  GGUF, je Modell ein Ordner (Modell + mmproj) – in config.yaml als ${modelle}/<Ordner>/<Datei>.gguf\r\n"
                + "  exl3\\       exllamav3, je Modell ein Ordner\r\n"
                + "  flm\\        FastFlowLM (FLM_MODEL_PATH)\r\n"
                + "Fehlt eine Datei, blendet der Local AI Manager das Modell aus.\r\n");
        }
        catch { }
        return moved;
    }
}
