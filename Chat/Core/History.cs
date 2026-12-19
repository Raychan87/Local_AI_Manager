using System.Text.Json;
using System.Text.Json.Serialization;

namespace Local_AI_Chat;

internal sealed class Attachment
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "file";          // image | video | text | file
    public string? RelativePath { get; set; }           // relativ zum Datenordner
    public string? Upload { get; set; }                 // upload:… beim Bild-MCP (für Bild-Werkzeuge)
    public string? Mime { get; set; }
    /// <summary>Datei auf Wunsch des Nutzers gelöscht (personenbezogene Daten); im Verlauf bleibt nur der Name.</summary>
    public bool Deleted { get; set; }
    /// <summary>Bewegtes Bild oder Video: GIF/WebP mit mehreren Bildern, MP4, WebM.</summary>
    public bool Animated { get; set; }
    /// <summary>Länge der Animation in Sekunden, falls bekannt.</summary>
    public double? Duration { get; set; }
    /// <summary>Einzelbilder der Animation (für Modelle ohne Video), in zeitlicher Reihenfolge.</summary>
    public List<AttachmentFrame>? Frames { get; set; }
    /// <summary>GIF/WebP als Video (MP4 von ffmpeg oder WebM der Oberfläche) für Modelle mit Video, relativ zum Datenordner.</summary>
    public string? VideoPath { get; set; }
}

/// <summary>Ein Einzelbild einer Animation: PNG relativ zum Datenordner und Zeitpunkt in Sekunden.</summary>
internal sealed class AttachmentFrame
{
    public string RelativePath { get; set; } = "";
    public double? Seconds { get; set; }
}

/// <summary>Bild, das das Modell per files_view ansehen wollte: Datei (voller Pfad) und Nummer der Seite bzw. des Bildes.</summary>
internal sealed class ViewImage
{
    public string Path { get; set; } = "";
    public int Index { get; set; }
    public string Label { get; set; } = "";
    /// <summary>
    /// Ursprungsdatei, wenn <see cref="Path"/> ein Einzelbild ist, das files_view aus einer Animation, einem Video oder einem
    /// WebP gemacht hat (liegt im Ordner media des Chats und wird mit der Nachricht gelöscht).
    /// </summary>
    public string? Source { get; set; }
    /// <summary>Video für Modelle mit Video statt der Einzelbilder (voller Pfad: das Video selbst oder ein MP4 im Ordner media).</summary>
    public string? Video { get; set; }
}

/// <summary>Datei, die die KI für den Nutzer erzeugt hat (Dateikarte im Chat: öffnen, speichern, im Ordner zeigen).</summary>
internal sealed class OutputFile
{
    public string Path { get; set; } = "";              // „Ort/relativ“ wie bei den files_-Werkzeugen
    public string Name { get; set; } = "";
    public long Size { get; set; }
}

internal sealed class ToolCall
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "{}";
}

internal sealed class Stats
{
    public double? TokPerSec { get; set; }
    public double? PromptTokPerSec { get; set; }
    public int? TokensOut { get; set; }
    public int? TokensIn { get; set; }
    public double Seconds { get; set; }
    public string? Model { get; set; }
    /// <summary>Kontextgröße des Modells bei dieser Antwort, falls bekannt (Anzeige „45k / 128k“).</summary>
    public int? Context { get; set; }
    /// <summary>Stammt von vor einer Komprimierung: TokensIn gilt nicht mehr für den heutigen Verlauf.</summary>
    public bool Outdated { get; set; }
}

internal sealed class ChatImage
{
    public string RelativePath { get; set; } = "";      // Vorschau, relativ zum Datenordner (chats/<id>/…)
    public string? Original { get; set; }               // Download-Adresse beim Bild-MCP (volle Größe)
}

internal sealed class Message
{
    public string Role { get; set; } = "user";          // user | assistant | tool | summary (Komprimierung)
    public string Text { get; set; } = "";
    public string? Thinking { get; set; }
    public double? ThinkingSeconds { get; set; }
    public List<Attachment> Attachments { get; set; } = new();
    public List<ToolCall> ToolCalls { get; set; } = new();
    public string? ToolCallId { get; set; }             // tool: Antwort auf diesen Aufruf
    public string? ToolName { get; set; }
    public List<ChatImage> Images { get; set; } = new();
    /// <summary>tool (files_view): Bilder, die das Modell sehen soll (werden bei jeder Anfrage frisch aus der Datei gelesen).</summary>
    public List<ViewImage> Views { get; set; } = new();
    public List<OutputFile> Files { get; set; } = new();   // tool: erzeugte Dateien (files_write, files_create_document)
    public Stats? Stats { get; set; }
    public bool Limit { get; set; }                     // assistant: Antwort nach erreichter Rundengrenze (Knopf „Weiterarbeiten“)
    public bool Error { get; set; }
    /// <summary>user: Hinweis der App nur für die KI (nicht im Verlauf sichtbar), z. B. was der Nutzer rückgängig gemacht hat.</summary>
    public string? Note { get; set; }
    /// <summary>Nach dieser Nachricht wurde komprimiert: belegte Token vorher und nachher (Hinweis im Verlauf).</summary>
    public int[]? Compacted { get; set; }
}

internal sealed class Conversation
{
    public string Id { get; set; } = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
    public string Title { get; set; } = "Neuer Chat";
    /// <summary>Herkunft des Titels: null = vorläufig (Anfang der Frage), "ai" = von der KI erzeugt, "user" = selbst umbenannt (bleibt).</summary>
    public string? TitleSource { get; set; }
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime Modified { get; set; } = DateTime.Now;
    public string? Model { get; set; }
    /// <summary>Projekt des Chats; IDs früherer Projekte (vor dem Umbau 11.12.2026) passen zu keinem Projekt mehr.</summary>
    public string? ProjectId { get; set; }
    /// <summary>Bereich (<see cref="Central"/>: work, private, anonymous), ab der ersten Nachricht fest; null = anonym (auch alle Chats von vor dem 12.12.2026).</summary>
    public string? Hub { get; set; }
    /// <summary>Freigegebene Ordner dieses Chats.</summary>
    public List<FolderGrant> Folders { get; set; } = new();
    /// <summary>Rückfrage-Modus (<see cref="PermissionModes"/>).</summary>
    public string Mode { get; set; } = PermissionModes.AskChanges;
    /// <summary>Befehle ausführen erlaubt.</summary>
    public bool Commands { get; set; }
    /// <summary>Git-Rechte der KI in diesem Chat.</summary>
    public GitRights Git { get; set; } = new();
    /// <summary>Datei-Aktionen der KI in diesem Chat (Inhalte in chats/&lt;id&gt;/changes/&lt;Änderung&gt;.json).</summary>
    public List<ChangeSummary> Changes { get; set; } = new();
    /// <summary>Rückgängig gemachte Arbeitsschritte, die die KI noch nicht erfahren hat (kommen als Hinweis an die nächste Nachricht).</summary>
    public List<string> PendingNotes { get; set; } = new();
    public List<Message> Messages { get; set; } = new();
}

/// <summary>
/// Git-Rechte der KI je Chat (Entscheidung des Nutzers 17.12.2026): Lesen (status, diff, log, show) an/aus; Commit und
/// Push/Pull je „off“, „ask“ (Rückfrage) oder „on“. Standard: Lesen an, Commit fragen, Push aus.
/// </summary>
internal sealed class GitRights
{
    public const string Off = "off", Ask = "ask", On = "on";
    public bool Read { get; set; } = true;
    public string Commit { get; set; } = Ask;
    public string Push { get; set; } = Off;

    public static string Normalize(string? v, string fallback) => v is Off or Ask or On ? v : fallback;
    public bool Any => Read || Commit != Off || Push != Off;
}

/// <summary>Kurzfassung einer Datei-Aktion für die Liste „Geändert“.</summary>
internal sealed class ChangeSummary
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Target { get; set; }
    public DateTime Time { get; set; }
    /// <summary>Vom Nutzer rückgängig gemacht.</summary>
    public bool Reverted { get; set; }
}

/// <summary>Eintrag der Chatliste.</summary>
internal sealed record ChatSummary(string Id, string Title, DateTime Modified, string? ProjectId, string? Hub);

/// <summary>Unterhaltungen in %APPDATA%\Local_AI_Chat\chats\&lt;id&gt;.json, Bilder/Anhänge in chats\&lt;id&gt;\.</summary>
internal static class History
{
    public static string ChatsFolder => Path.Combine(Settings.DataFolder, "chats");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string FilesFolder(string id) => Path.Combine(ChatsFolder, id);

    public static List<ChatSummary> List()
    {
        var list = new List<ChatSummary>();
        if (!Directory.Exists(ChatsFolder)) return list;
        foreach (string f in Directory.GetFiles(ChatsFolder, "*.json"))
        {
            try
            {
                using JsonDocument d = JsonDocument.Parse(File.ReadAllText(f));
                list.Add(new ChatSummary(Path.GetFileNameWithoutExtension(f),
                          d.RootElement.TryGetProperty("Title", out JsonElement t) ? t.GetString() ?? "?" : "?",
                          d.RootElement.TryGetProperty("Modified", out JsonElement m) && m.TryGetDateTime(out DateTime z) ? z : File.GetLastWriteTime(f),
                          d.RootElement.TryGetProperty("ProjectId", out JsonElement pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null,
                          d.RootElement.TryGetProperty("Hub", out JsonElement h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null));
            }
            catch { }
        }
        return list.OrderByDescending(x => x.Modified).ToList();
    }

    public static Conversation? Load(string id)
    {
        if (id.Contains('/') || id.Contains('\\') || id.Contains("..")) return null;
        try { return JsonSerializer.Deserialize<Conversation>(File.ReadAllText(Path.Combine(ChatsFolder, id + ".json"))); }
        catch { return null; }
    }

    /// <param name="touch">Änderungszeit setzen (false: z. B. nur der Stand der Gedächtnis-Pflege, Reihenfolge der Liste bleibt).</param>
    public static void Save(Conversation c, bool touch = true)
    {
        Directory.CreateDirectory(ChatsFolder);
        if (touch) c.Modified = DateTime.Now;
        string target = Path.Combine(ChatsFolder, c.Id + ".json");
        string json;
        lock (c) json = JsonSerializer.Serialize(c, Options);   // Sub-Agenten im Hintergrund ergänzen c.Changes (ChatController.RecordChange)
        File.WriteAllText(target + ".tmp", json);
        File.Move(target + ".tmp", target, true);
    }

    public static void Delete(string id)
    {
        if (id.Contains('/') || id.Contains('\\') || id.Contains("..")) return;
        try { File.Delete(Path.Combine(ChatsFolder, id + ".json")); } catch { }
        try { if (Directory.Exists(FilesFolder(id))) Directory.Delete(FilesFolder(id), true); } catch { }
    }
}
