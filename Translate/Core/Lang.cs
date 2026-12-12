using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Local_AI_Translate;

// Gleicher Inhalt in Chat/Core, Translate/Core und Manager/Core (nur der Namensraum ist anders) – alle drei Programme lesen
// und schreiben dieselbe Datei language.json. Änderungen bitte in allen drei Dateien machen.

/// <summary>
/// Sprache der Oberfläche (Deutsch/Englisch), gemeinsam für alle Local-AI-Programme in
/// %APPDATA%\Local_AI\Config\language.json bzw. ~/.config/Local_AI/Config/language.json: „system“, „de“ oder „en“.
/// Eigene Datei, weil ältere Programme appearance.json ohne fremde Schlüssel neu schreiben.
/// Texte: Schlüssel „bereich.element“ in Lang/de.json und Lang/en.json (in die Core-Bibliothek eingebettet), Platzhalter {0}.
/// Fehlt ein Schlüssel, gilt die andere Sprache, sonst der Schlüssel selbst.
/// </summary>
internal static class Lang
{
    public const string System = "system", German = "de", English = "en";

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", "Config", "language.json");

    /// <summary>Gespeicherte Wahl: <see cref="System"/>, <see cref="German"/> oder <see cref="English"/>.</summary>
    public static string Setting { get; private set; } = System;

    /// <summary>Gültige Sprache: „de“ oder „en“ (bei „system“ aus der Systemsprache).</summary>
    public static string Current { get; private set; } = SystemLanguage;

    public static bool IsGerman => Current == German;

    /// <summary>Deutsch, wenn die Sprache des Systems Deutsch ist, sonst Englisch.</summary>
    public static string SystemLanguage =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("de", StringComparison.OrdinalIgnoreCase) ? German : English;

    /// <summary>Die gültige Sprache hat sich geändert (auch durch ein anderes Programm, nur mit <see cref="Watch"/>). Beliebiger Thread.</summary>
    public static event Action? Changed;

    private static readonly Dictionary<string, Dictionary<string, string>> tables = new();
    private static readonly object gate = new();
    private static FileSystemWatcher? watcher;
    private static System.Threading.Timer? debounce;

    static Lang() => Load();

    /// <summary>Einstellung lesen (passiert beim ersten Zugriff von selbst).</summary>
    public static void Load()
    {
        string setting = Read();
        lock (gate) { Setting = setting; Current = Effective(setting); }
    }

    /// <summary>Speichern und übernehmen. Gibt zurück, ob sich die gültige Sprache geändert hat.</summary>
    public static bool Save(string setting)
    {
        setting = Normalize(setting);
        bool changed;
        lock (gate)
        {
            changed = Effective(setting) != Current;
            Setting = setting;
            Current = Effective(setting);
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, new JsonObject { ["language"] = setting }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
        if (changed) Changed?.Invoke();
        return changed;
    }

    /// <summary>Text zum Schlüssel in der gültigen Sprache.</summary>
    public static string T(string key) =>
        Table(Current).TryGetValue(key, out string? s) || Table(Current == German ? English : German).TryGetValue(key, out s) ? s : key;

    /// <summary>Alle Texte der gültigen Sprache, fehlende aus der anderen (für Oberflächen in HTML).</summary>
    public static Dictionary<string, string> Texts()
    {
        var all = new Dictionary<string, string>(Table(Current == German ? English : German), StringComparer.Ordinal);
        foreach (var (k, v) in Table(Current)) all[k] = v;
        return all;
    }

    /// <summary>Text mit Platzhaltern {0}, {1} …</summary>
    public static string T(string key, params object?[] args)
    {
        string s = T(key);
        try { return string.Format(CultureInfo.CurrentCulture, s, args); }
        catch (FormatException) { return s; }
    }

    /// <summary>Auswahl für die Einstellungen: (Wert, Anzeige).</summary>
    public static IReadOnlyList<(string Value, string Text)> Choices => new[]
    {
        (System, T("lang.system", SystemLanguage == German ? "Deutsch" : "English")),
        (German, "Deutsch"),
        (English, "English"),
    };

    /// <summary>Datei beobachten (für Programme, die sofort umschalten). Ereignisse kurz hintereinander werden zusammengefasst.</summary>
    public static void Watch()
    {
        if (watcher != null) return;
        try
        {
            string folder = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(folder);
            debounce = new System.Threading.Timer(_ =>
            {
                string setting = Read();
                bool changed;
                lock (gate)
                {
                    changed = Effective(setting) != Current;
                    Setting = setting;
                    Current = Effective(setting);
                }
                if (changed) Changed?.Invoke();
            }, null, Timeout.Infinite, Timeout.Infinite);
            watcher = new FileSystemWatcher(folder, Path.GetFileName(FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            FileSystemEventHandler handler = (_, _) => debounce.Change(200, Timeout.Infinite);
            watcher.Changed += handler;
            watcher.Created += handler;
            watcher.Renamed += (_, _) => debounce.Change(200, Timeout.Infinite);
            watcher.EnableRaisingEvents = true;
        }
        catch { watcher = null; }
    }

    private static string Effective(string setting) => setting == System ? SystemLanguage : setting;

    private static string Normalize(string? s) => s?.Trim().ToLowerInvariant() switch { German => German, English => English, _ => System };

    private static string Read()
    {
        try
        {
            if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject o)
                return Normalize(o["language"]?.GetValue<string>());
        }
        catch { }
        return System;
    }

    private static Dictionary<string, string> Table(string lang)
    {
        lock (tables)
        {
            if (tables.TryGetValue(lang, out var t)) return t;
            t = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using Stream? s = typeof(Lang).Assembly.GetManifestResourceStream($"Lang/{lang}.json");
                if (s != null && JsonNode.Parse(s) is JsonObject o)
                    foreach (var (k, v) in o)
                        if (v is JsonValue val && val.TryGetValue(out string? text)) t[k] = text;
            }
            catch { }
            tables[lang] = t;
            return t;
        }
    }
}
