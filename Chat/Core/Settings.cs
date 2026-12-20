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

    public string Server { get; set; } = "127.0.0.1";
    public int SwapPort { get; set; } = 9292;
    public int McpPort { get; set; } = 9294;
    /// <summary>Port von SearXNG (Suchdienst des Managers) auf einem anderen PC; ohne Bedienfeld, Standard 9296.</summary>
    public int SearchPort { get; set; } = 9296;
    public string? EncryptedKey { get; set; }
    public string? LastModel { get; set; }
    // Früher: Ordner der Zentralen (eine Zentrale, dann Work/Privat). Das Programm nutzt sie nicht mehr; sie bleiben in der
    // settings.json, bis migrate-areas.bat sie in die Bereiche (areas.json) übernommen hat.
    public string CentralFolder { get; set; } = "";
    public string WorkFolder { get; set; } = "";
    public string PrivateFolder { get; set; } = "";
    /// <summary>Allgemeine Skills (für alle Chats, auch anonyme); leer = hub\.agents\skills im Datenordner.</summary>
    public string SharedSkillsFolder { get; set; } = "";
    /// <summary>Ordner, die der Nutzer für Chats freigeben kann (je Chat gewählt).</summary>
    public List<Location> Locations { get; set; } = new();
    /// <summary>Git-Konten (Host, Name, E-Mail, SSH-Schlüssel); Tokens liegen im Anmeldespeicher von Git, nicht hier.</summary>
    public List<GitAccount> GitAccounts { get; set; } = new();
    /// <summary>Git-Repos mit fremdem Besitzer (z. B. Netzlaufwerk), die der Nutzer im Reiter „Git“ freigegeben hat (voller Pfad).</summary>
    public List<string> TrustedRepos { get; set; } = new();
    /// <summary>Ausgeschaltete Skills (Ordnernamen).</summary>
    public List<string> DisabledSkills { get; set; } = new();
    /// <summary>Ausgeschaltete mitgelieferte Regeln für verbotene Befehle (IDs aus <see cref="CommandGuard.BuiltIn"/>).</summary>
    public List<string> DisabledCommandRules { get; set; } = new();
    /// <summary>Eigene Regeln für verbotene Befehle.</summary>
    public List<CommandRule> CustomCommandRules { get; set; } = new();
    public bool ImageToolsEnabled { get; set; } = true;
    public bool WebToolsEnabled { get; set; } = true;
    /// <summary>Vorgabe für neue Chats: Sub-Agent „Helfer“ (nur lesen, Web und Dateien) darf beauftragt werden.</summary>
    public bool HelperEnabled { get; set; } = true;
    /// <summary>Lokale Modelle: früheren Denktext mit dem Verlauf zurückschicken (sonst sehen sie leere Denkblöcke).</summary>
    public bool SendThinking { get; set; } = true;
    /// <summary>Lokales Qwen4: nach Werkzeug-Ergebnissen eine leere Nutzer-Nachricht anhängen, damit es wieder nachdenkt.</summary>
    public bool Qwen4EmptyTurn { get; set; } = true;
    /// <summary>Modell des Helfers (Sub-Agent), auch eines externen Anbieters; leer = wie der Chat.</summary>
    public string HelperModel { get; set; } = "";
    /// <summary>Vervollständigung im Code-Editor: Modell (auch extern); leer = aus.</summary>
    public string CodeCompletionModel { get; set; } = "";
    /// <summary>Wann die Vervollständigung von selbst kommt: "all" (nach Tipp-Pause), "comments" (nur nach Kommentarzeichen), "manual" (nur Alt+\).</summary>
    public string CodeCompletionTrigger { get; set; } = "all";
    /// <summary>Beim Komprimieren wörtlich behalten: Anteil des Kontexts in Prozent (10–50).</summary>
    public int CompactKeepPercent { get; set; } = 20;
    /// <summary>Zuletzt gemeldete Kontextgröße je lokalem Modell (für die Anzeige, solange es nicht geladen ist).</summary>
    public Dictionary<string, int> ContextSizes { get; set; } = new();
    /// <summary>Knopf „Browser“: echter Browser für die KI (sichtbares Fenster); Standard aus.</summary>
    public bool BrowserToolsEnabled { get; set; }
    /// <summary>Werbeblocker (uBlock Origin Lite) im Browser der KI; Standard an. Gilt beim nächsten Öffnen des Fensters.</summary>
    public bool AdBlockEnabled { get; set; } = true;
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
    [JsonIgnore] public string SearchBase => $"http://{Server}:{(LocalPorts.IsLocal(Server) ? LocalPorts.Search : SearchPort)}";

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
