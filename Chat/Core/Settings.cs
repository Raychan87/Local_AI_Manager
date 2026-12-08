using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Local_AI_Chat;

/// <summary>
/// Schützt den API-Key in settings.json. Jedes Programm setzt seine Fassung in <see cref="Settings.KeyProtector"/>
/// (Windows: DPAPI, lesbar nur für diesen Windows-Benutzer; Linux: Datei nur für den eigenen Benutzer lesbar).
/// </summary>
internal interface IKeyProtector
{
    string Protect(string key);
    string Unprotect(string stored);
}

/// <summary>
/// Einstellungen in settings.json, Verläufe und Bilder im Datenordner.
/// Alles in einem Ordner: Windows %APPDATA%\Local_AI\Chat, Linux ~/.config/Local_AI/Chat (Entscheidung des Nutzers 08.12.2026).
/// Der API-Key liegt nur über <see cref="KeyProtector"/> geschützt in settings.json; ohne gespeicherten Key gilt LLAMA_SWAP_KEY.
/// </summary>
internal sealed class Settings
{
    /// <summary>Ordner der Einstellungen; mit --data &lt;Ordner&gt; abweichend (z. B. Demo/Test).</summary>
    public static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", "Chat");

    /// <summary>Datenordner (Verläufe, Anhänge, Bilder): gleich <see cref="Folder"/>.</summary>
    public static string DataFolder { get; set; } = Folder;

    /// <summary>Ordner für Oberfläche (ui) und Browser-Cache (WebView2): gleich <see cref="Folder"/>; bei --data darin unter _local.</summary>
    public static string LocalFolder { get; set; } = Folder;

    /// <summary>Schutz für den API-Key; vom Programm vor dem ersten Zugriff auf <see cref="Key"/> gesetzt.</summary>
    public static IKeyProtector? KeyProtector { get; set; }

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public const string DefaultSystemPrompt =
        "Du bist ein hilfreicher Assistent und läufst lokal auf dem PC des Nutzers. Antworte in der Sprache des Nutzers (meist Deutsch), " +
        "klar und gut gegliedert mit Markdown (Überschriften, Listen, Tabellen, Codeblöcke mit Sprache). Diagramme als ```mermaid-Codeblock. " +
        "Für aktuelle Fakten, Nachrichten oder wenn du unsicher bist: das Werkzeug web_search nutzen und danach wichtige Treffer mit " +
        "web_read öffnen; nenne die Quellen als Links. Bilder erzeugst oder bearbeitest du mit den image_-Werkzeugen, animierte Sticker " +
        "mit animation_sticker – sie erscheinen " +
        "automatisch im Chat, beschreibe sie danach nur kurz (Rezept, Modell, Seed). Angehängte Bilder haben einen Wert upload:…, den du " +
        "bei Bild-Werkzeugen als Parameter image angibst.";

    public string Server { get; set; } = "127.0.0.1";
    public int SwapPort { get; set; } = 9292;
    public int McpPort { get; set; } = 9294;
    public string? EncryptedKey { get; set; }
    public string SystemPrompt { get; set; } = DefaultSystemPrompt;
    public string? LastModel { get; set; }
    /// <summary>Zuletzt gewählter Agent (für neue Chats ohne Projekt-Vorgabe).</summary>
    public string? LastAgent { get; set; }
    /// <summary>Ordner, die der Nutzer für Chats freigeben kann (je Chat gewählt).</summary>
    public List<Location> Locations { get; set; } = new();
    /// <summary>KI-Gedächtnis an (Hauptschalter); je Chat zusätzlich über den Agenten bzw. den Schalter in der Eingabeleiste.</summary>
    public bool MemoryEnabled { get; set; } = true;
    /// <summary>Gedächtnis-Pflege im Hintergrund nach Chat-Ende (Chat wechseln, neuer Chat; Liegengebliebenes beim Start).</summary>
    public bool MemoryCurate { get; set; } = true;
    /// <summary>Modell der Gedächtnis-Pflege; leer = wie der Chat.</summary>
    public string MemoryModel { get; set; } = "";
    /// <summary>Ausgeschaltete Skills (Ordnernamen).</summary>
    public List<string> DisabledSkills { get; set; } = new();
    public bool ImageToolsEnabled { get; set; } = true;
    public bool WebToolsEnabled { get; set; } = true;
    /// <summary>
    /// Früheres Design dieses Programms ("system", "light", "dark"). Gilt jetzt gemeinsam für alle Programme in
    /// appearance.json (<see cref="Appearance"/>); hier nur noch als Vorgabe, solange es die Datei nicht gibt.
    /// </summary>
    public string Theme { get; set; } = "system";
    public int WindowWidth { get; set; } = 1200;
    public int WindowHeight { get; set; } = 820;

    [JsonIgnore]
    public string Key
    {
        get
        {
            if (EncryptedKey != null && KeyProtector != null)
            {
                try { return KeyProtector.Unprotect(EncryptedKey); }
                catch { }
            }
            return (Environment.GetEnvironmentVariable("LLAMA_SWAP_KEY")
                    ?? Environment.GetEnvironmentVariable("LLAMA_SWAP_KEY", EnvironmentVariableTarget.User) ?? "").Trim();
        }
        set
        {
            EncryptedKey = string.IsNullOrWhiteSpace(value) ? null
                : (KeyProtector ?? throw new InvalidOperationException("Settings.KeyProtector fehlt")).Protect(value.Trim());
        }
    }

    // Server ist dieser PC: Ports aus dem Manager (ports.json), sonst die eigenen
    [JsonIgnore] public int ActiveSwapPort => LocalPorts.IsLocal(Server) ? LocalPorts.Swap : SwapPort;
    [JsonIgnore] public int ActiveMcpPort => LocalPorts.IsLocal(Server) ? LocalPorts.Mcp : McpPort;
    [JsonIgnore] public string SwapBase => $"http://{Server}:{ActiveSwapPort}";
    [JsonIgnore] public string McpBase => $"http://{Server}:{ActiveMcpPort}";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        string json = JsonSerializer.Serialize(this, Options);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, json);
            return;
        }
        // Linux: Ordner und Datei nur für den eigenen Benutzer (der API-Key steht darin)
        Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using (var writer = new StreamWriter(FilePath, new UTF8Encoding(false), options)) writer.Write(json);
        File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);   // falls die Datei schon da war
    }
}
