using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Local_AI_Manager;

/// <summary>
/// Einstellungen des Managers für diesen Benutzer in settings.json (Windows: %APPDATA%\Local_AI_Manager,
/// Linux: ~/.config/Local_AI_Manager). Beim Schreiben bleiben die übrigen Schlüssel der Datei erhalten
/// (unter Linux steht dort auch der Datenordner).
/// </summary>
internal static class UserSettings
{
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", "Manager");

    private static string SettingsFile => Path.Combine(Folder, "settings.json");
    private static readonly object fileLock = new();

    /// <summary>
    /// Bisheriges Design; Standard „Wie System“. In der Datei als "system", "light" oder "dark". Gilt unter Windows nur noch als
    /// Vorgabe, solange es die gemeinsame appearance.json (<see cref="Appearance"/>) nicht gibt.
    /// </summary>
    public static AppTheme Theme
    {
        get => GetString("theme") switch { "light" => AppTheme.Light, "dark" => AppTheme.Dark, _ => AppTheme.System };
        set => SetString("theme", value switch { AppTheme.Light => "light", AppTheme.Dark => "dark", _ => "system" });
    }

    /// <summary>Wert eines Schlüssels als Text, null = fehlt oder leer.</summary>
    public static string? GetString(string key)
    {
        lock (fileLock)
        {
            try
            {
                return Load()[key] is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : null;
            }
            catch { return null; }
        }
    }

    /// <summary>Schlüssel setzen (null = entfernen); die übrigen Schlüssel bleiben.</summary>
    public static void SetString(string key, string? value)
    {
        lock (fileLock)
        {
            JsonObject all = Load();
            if (value == null) all.Remove(key); else all[key] = value;
            Directory.CreateDirectory(Folder);
            string tmp = SettingsFile + ".tmp";
            File.WriteAllText(tmp, all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, SettingsFile, true);
        }
    }

    private static JsonObject Load()
    {
        try
        {
            if (File.Exists(SettingsFile) && JsonNode.Parse(File.ReadAllText(SettingsFile)) is JsonObject o) return o;
        }
        catch { }
        return new JsonObject();
    }
}
