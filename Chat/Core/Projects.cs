using System.Text;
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

/// <summary>Datei im Projekt (Wissen für jeden Chat des Projekts).</summary>
internal sealed class ProjectFile
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
}

/// <summary>
/// Projekt wie bei Claude: Chats darin teilen Anweisung, Dateien und Vorgaben für neue Chats (Agent, Ordner) und ggf.
/// ein eigenes Gedächtnis. Gespeichert in &lt;Datenordner&gt;/projects/&lt;id&gt;/project.json, Dateien in …/files/.
/// </summary>
internal sealed class Project
{
    public string Id { get; set; } = DateTime.Now.ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N")[..6];
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string? AgentId { get; set; }
    public List<FolderGrant> Folders { get; set; } = new();
    /// <summary>"global" (globales Gedächtnis), "project" (nur das des Projekts), "both" (liest beide, schreibt ins Projekt).</summary>
    public string MemoryScope { get; set; } = "both";
    public List<ProjectFile> Files { get; set; } = new();
    public DateTime Created { get; set; } = DateTime.Now;
}

internal static class Projects
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Höchstens so viel Text aus Projektdateien geht an das Modell (alle Dateien zusammen, Zeichen).</summary>
    private const int MaxKnowledgeChars = 120_000;

    public static string Root => Path.Combine(Settings.DataFolder, "projects");
    public static string Folder(string id) => Path.Combine(Root, Safe(id));
    public static string FilesFolder(string id) => Path.Combine(Folder(id), "files");

    /// <summary>IDs ohne Pfadzeichen (sie kommen aus der Oberfläche).</summary>
    private static string Safe(string id) => id.Contains('/') || id.Contains('\\') || id.Contains("..") || id.Length == 0
        ? throw new ArgumentException("Ungültige Projekt-ID") : id;

    public static List<Project> List()
    {
        var list = new List<Project>();
        if (!Directory.Exists(Root)) return list;
        foreach (string d in Directory.GetDirectories(Root))
            if (Load(System.IO.Path.GetFileName(d)) is Project p) list.Add(p);
        return list.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static Project? Load(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        try { return JsonSerializer.Deserialize<Project>(File.ReadAllText(Path.Combine(Folder(id), "project.json")), Options); }
        catch { return null; }
    }

    public static void Save(Project p)
    {
        string folder = Folder(p.Id);
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "project.json");
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(p, Options));
        File.Move(file + ".tmp", file, true);
    }

    /// <summary>Projekt samt Dateien und Gedächtnis löschen (die Chats bleiben, ohne Projekt).</summary>
    public static void Delete(string id)
    {
        try { Directory.Delete(Folder(id), true); } catch { }
    }

    /// <summary>Dateiname ohne Pfad und ohne verbotene Zeichen.</summary>
    public static string SafeFileName(string name)
    {
        string n = Path.GetFileName(name.Replace('\\', '/').Split('/')[^1]);
        n = string.Concat(n.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        return n.Length == 0 || n is "." or ".." ? "datei" : n;
    }

    public static void AddFile(Project p, string name, byte[] data)
    {
        name = SafeFileName(name);
        Directory.CreateDirectory(FilesFolder(p.Id));
        File.WriteAllBytes(Path.Combine(FilesFolder(p.Id), name), data);
        p.Files.RemoveAll(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        p.Files.Add(new ProjectFile { Name = name, Size = data.Length });
        p.Files.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
    }

    public static void DeleteFile(Project p, string name)
    {
        name = SafeFileName(name);
        try { File.Delete(Path.Combine(FilesFolder(p.Id), name)); } catch { }
        p.Files.RemoveAll(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Projektdateien als Text für die Systemanweisung (nur lesbare Textdateien, gekürzt).</summary>
    public static string Knowledge(Project p)
    {
        var text = new StringBuilder();
        int left = MaxKnowledgeChars;
        foreach (ProjectFile f in p.Files)
        {
            string path = Path.Combine(FilesFolder(p.Id), f.Name);
            if (left <= 0) { text.Append($"\n[{f.Name}: weggelassen, das Projektwissen ist zu groß]"); continue; }
            string? content = FileTools.ReadText(path, out _);
            if (content == null) { text.Append($"\n[{f.Name}: keine Textdatei, Inhalt nicht verfügbar]"); continue; }
            if (content.Length > left) content = content[..left] + "\n… (gekürzt)";
            left -= content.Length;
            text.Append($"\n\n<datei name=\"{f.Name}\">\n{content}\n</datei>");
        }
        return text.ToString();
    }
}
