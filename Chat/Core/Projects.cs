using System.Text.Json;

namespace Local_AI_Chat;

/// <summary>Ein Ordner des Betriebssystems, den der Nutzer in den Einstellungen freigegeben hat (Name für die KI, Pfad).</summary>
internal sealed class Location
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

/// <summary>Freigabe eines Ortes für einen Chat bzw. als Vorgabe eines Projekts.</summary>
internal sealed class FolderGrant
{
    public string LocationId { get; set; } = "";
    /// <summary>false = nur lesen, true = Vollzugriff.</summary>
    public bool Write { get; set; }
}

/// <summary>
/// Projekt: ein beliebiger Ordner mit eigener AGENTS.md (und eigenem Wissen und Skills darin). <see cref="Hub"/> legt den Bereich
/// aller Chats im Projekt fest (Work, Privat oder ohne Zentrale); mit Zentrale hat das Projekt Vorrang. Der Chat merkt sich nur die Liste (projects.json im
/// Einstellungsordner); der Ordner selbst gehört dem Nutzer.
/// </summary>
internal sealed class Project
{
    public string Id { get; set; } = "p" + Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>Bereich der Chats im Projekt (<see cref="Central"/>: work, private, anonymous); null = aus der Zeit vor den zwei Zentralen.</summary>
    public string? Hub { get; set; }
    /// <summary>Früher: Zentrale zusätzlich verwenden. Ohne <see cref="Hub"/> gilt: an = Privat (die bisherige Zentrale), aus = ohne Zentrale.</summary>
    public bool UseCentral { get; set; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    public string HubOrDefault => Hub != null ? Central.Normalize(Hub) : UseCentral ? Central.Private : Central.Anonymous;
    /// <summary>Weitere freigegebene Ordner als Vorgabe für neue Chats im Projekt.</summary>
    public List<FolderGrant> Folders { get; set; } = new();
}

/// <summary>
/// Liste der Projekte in projects.json. Die früheren Projekte (Ordner projects/ im Datenordner) werden nicht übernommen und
/// bleiben unangetastet liegen; Chats mit deren IDs erscheinen in der normalen Liste (Entscheidung des Nutzers 11.12.2026).
/// </summary>
internal static class Projects
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static string FilePath => System.IO.Path.Combine(Settings.Folder, "projects.json");

    public static List<Project> List()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<List<Project>>(File.ReadAllText(FilePath), Options) is List<Project> list)
                return list.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception ex) { AppLog.Error(ex); }
        return new();
    }

    public static Project? Load(string? id) => string.IsNullOrEmpty(id) ? null : List().FirstOrDefault(p => p.Id == id);

    private static void Write(List<Project> list)
    {
        Directory.CreateDirectory(Settings.Folder);
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(list, Options));
        File.Move(FilePath + ".tmp", FilePath, true);
    }

    public static void Save(Project p)
    {
        List<Project> list = List();
        list.RemoveAll(x => x.Id == p.Id);
        list.Add(p);
        Write(list);
    }

    /// <summary>Projekt aus der Liste nehmen; der Ordner bleibt, die Chats bleiben (ohne Projekt).</summary>
    public static void Delete(string id)
    {
        List<Project> list = List();
        if (list.RemoveAll(x => x.Id == id) > 0) Write(list);
    }

    /// <summary>Voller Pfad des Projektordners, null wenn er fehlt oder nicht erreichbar ist.</summary>
    public static string? RootOf(Project p)
    {
        try
        {
            if (p.Path.Trim().Length == 0) return null;
            string root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p.Path.Trim()));
            return Directory.Exists(root) ? root : null;
        }
        catch { return null; }
    }
}
