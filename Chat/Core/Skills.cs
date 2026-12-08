using System.Text;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>Ein Skill: Ordnername (ID), Name und Beschreibung aus dem Kopf der SKILL.md, Anleitung (Rest der Datei).</summary>
internal sealed record Skill(string Id, string Name, string Description, string Body, string Folder);

/// <summary>
/// Skills im Format von Claude/Copilot: je Skill ein Ordner in &lt;Datenordner&gt;/skills mit einer SKILL.md
/// (Kopf zwischen „---“ mit name und description, danach die Anleitung) und optional weiteren Dateien (Vorlagen,
/// Beispiele, Skripte). Im Systemprompt stehen nur Name und Beschreibung; die Anleitung lädt das Modell bei Bedarf
/// mit skill_load, weitere Dateien mit skill_read_file.
/// </summary>
internal static class Skills
{
    private const int MaxFileChars = 60_000;
    private const int MaxListedFiles = 100;

    public static string Folder => Path.Combine(Settings.DataFolder, "skills");

    /// <summary>Alle Skills (Ordner mit SKILL.md), nach Name sortiert.</summary>
    public static List<Skill> List()
    {
        var list = new List<Skill>();
        if (!Directory.Exists(Folder)) return list;
        foreach (string dir in Directory.GetDirectories(Folder))
            if (Read(dir) is Skill s) list.Add(s);
        return list.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static Skill? Find(string id) =>
        IsValidId(id) && Directory.Exists(Path.Combine(Folder, id)) ? Read(Path.Combine(Folder, id)) : null;

    private static Skill? Read(string dir)
    {
        string file = Path.Combine(dir, "SKILL.md");
        if (!File.Exists(file)) return null;
        try
        {
            var (head, body) = Split(File.ReadAllText(file));
            string id = Path.GetFileName(dir);
            return new Skill(id, head.GetValueOrDefault("name") is { Length: > 0 } n ? n : id, head.GetValueOrDefault("description") ?? "", body.Trim(), dir);
        }
        catch { return null; }
    }

    /// <summary>Kopf (einfaches YAML: „schlüssel: wert“, auch „>“/„|“-Blöcke) und Rest einer SKILL.md trennen.</summary>
    private static (Dictionary<string, string> Head, string Body) Split(string text)
    {
        var head = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---") return (head, text);
        int end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
        if (end < 0) return (head, text);
        string? key = null;
        var value = new StringBuilder();
        void Flush()
        {
            if (key != null) head[key] = value.ToString().Trim().Trim('"', '\'');
            key = null;
            value.Clear();
        }
        for (int i = 1; i < end; i++)
        {
            string l = lines[i];
            int colon = l.IndexOf(':');
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && colon > 0)
            {
                Flush();
                key = l[..colon].Trim();
                string v = l[(colon + 1)..].Trim();
                if (v is not (">" or "|" or ">-" or "|-")) value.Append(v);
            }
            else if (key != null && l.Trim().Length > 0) value.Append((value.Length > 0 ? " " : "") + l.Trim());
        }
        Flush();
        return (head, string.Join("\n", lines.Skip(end + 1)));
    }

    /// <summary>Ordnername eines Skills: nur Buchstaben, Ziffern, - und _ (keine Pfade).</summary>
    private static bool IsValidId(string id) =>
        id.Length > 0 && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') && !id.Contains("..");

    private static string IdFrom(string name)
    {
        var id = new StringBuilder();
        foreach (char c in name.Trim().ToLowerInvariant())
            id.Append(char.IsLetterOrDigit(c) ? c : '-');
        string s = id.ToString().Trim('-');
        while (s.Contains("--")) s = s.Replace("--", "-");
        return s.Length > 0 ? s : "skill";
    }

    // ------------------------------------------------------------------ Verwaltung (Einstellungen → Skills)

    /// <summary>Skill anlegen (id null) oder ändern: schreibt die SKILL.md, weitere Dateien bleiben. Ergebnis: ID.</summary>
    public static string Save(string? id, string name, string description, string body)
    {
        name = name.Trim();
        if (name.Length == 0) throw new Exception("Bitte einen Namen angeben.");
        if (id == null || !IsValidId(id))
        {
            string baseId = IdFrom(name);
            id = baseId;
            for (int i = 2; Directory.Exists(Path.Combine(Folder, id)); i++) id = $"{baseId}-{i}";
        }
        string dir = Path.Combine(Folder, id);
        Directory.CreateDirectory(dir);
        string text = $"---\nname: {OneLine(name)}\ndescription: {OneLine(description)}\n---\n\n{body.Trim()}\n";
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), text);
        return id;
    }

    private static string OneLine(string s) => s.Replace("\r", " ").Replace("\n", " ").Trim();

    /// <summary>
    /// Ordner übernehmen: enthält er eine SKILL.md, ist er ein Skill; sonst werden seine Unterordner mit SKILL.md
    /// übernommen. Vorhandene Skills gleichen Namens werden nicht überschrieben (Zusatz „-2“). Ergebnis: Anzahl.
    /// </summary>
    public static int Import(string source)
    {
        var dirs = File.Exists(Path.Combine(source, "SKILL.md"))
            ? new List<string> { source }
            : Directory.GetDirectories(source).Where(d => File.Exists(Path.Combine(d, "SKILL.md"))).ToList();
        foreach (string dir in dirs)
        {
            string baseId = IdFrom(Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)));
            string id = baseId;
            for (int i = 2; Directory.Exists(Path.Combine(Folder, id)); i++) id = $"{baseId}-{i}";
            Copy(dir, Path.Combine(Folder, id));
        }
        return dirs.Count;
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.GetFiles(from))
            if (new FileInfo(f).LinkTarget == null) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (string d in Directory.GetDirectories(from))
            if (new DirectoryInfo(d).LinkTarget == null && Path.GetFileName(d) is not (".git" or "node_modules")) Copy(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>Skill in den Papierkorb.</summary>
    public static async Task DeleteAsync(string id)
    {
        if (Find(id) is Skill s) await Trash.MoveAsync(s.Folder, folder: true);
    }

    /// <summary>Skills, die ein Agent nutzen darf: eingeschaltet und laut Agent erlaubt (null = alle).</summary>
    public static List<Skill> For(Agent agent, Settings settings) =>
        List().Where(s => !settings.DisabledSkills.Contains(s.Id) && (agent.Skills == null || agent.Skills.Contains(s.Id))).ToList();

    // ------------------------------------------------------------------ Werkzeuge für das Modell

    public static bool Handles(string name) => name is "skill_load" or "skill_read_file";

    public static JsonArray Definitions(List<Skill> skills) => new()
    {
        Tool("skill_load", "Lädt die Anleitung eines Skills (siehe Liste in der Systemanweisung) samt Liste seiner weiteren Dateien. " +
             "Lade einen Skill, bevor du eine Aufgabe erledigst, zu der er passt.",
             new JsonObject { ["name"] = Enum("Name des Skills", skills) }, "name"),
        Tool("skill_read_file", "Liest eine weitere Datei eines Skills (Vorlage, Beispiel, Referenz), wie sie skill_load auflistet.",
             new JsonObject
             {
                 ["name"] = Enum("Name des Skills", skills),
                 ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Pfad der Datei im Skill, z. B. templates/brief.md" },
             }, "name", "path"),
    };

    /// <summary>Abschnitt für die Systemanweisung: Name und Beschreibung je Skill.</summary>
    public static string Prompt(List<Skill> skills) =>
        "Skills sind Anleitungen für bestimmte Aufgaben. Passt einer zur Aufgabe, lade ihn zuerst mit skill_load und folge ihm:\n" +
        string.Join("\n", skills.Select(s => $"- {s.Name}: {s.Description}"));

    public static string Run(string name, JsonObject args, List<Skill> skills)
    {
        string wanted = (args["name"]?.ToString() ?? "").Trim();
        Skill? s = skills.FirstOrDefault(x => x.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase) || x.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (s == null) return $"Fehler: Kein Skill „{wanted}“. Verfügbar: {string.Join(", ", skills.Select(x => x.Name))}.";
        if (name == "skill_load")
        {
            var files = Directory.EnumerateFiles(s.Folder, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(s.Folder, f).Replace('\\', '/'))
                .Where(f => !f.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)).Take(MaxListedFiles + 1).ToList();
            var text = new StringBuilder($"# Skill „{s.Name}“\n\n{s.Body}");
            if (files.Count > 0)
                text.Append("\n\n## Weitere Dateien (mit skill_read_file lesen)\n" + string.Join("\n", files.Take(MaxListedFiles).Select(f => "- " + f))
                            + (files.Count > MaxListedFiles ? "\n- …" : ""));
            return text.ToString();
        }
        string rel = (args["path"]?.ToString() ?? "").Trim();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.Folder));
        string full = Path.GetFullPath(Path.Combine(root, rel));
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, cmp)) return "Fehler: Der Pfad liegt außerhalb des Skills.";
        if (!File.Exists(full)) return $"Fehler: Datei nicht gefunden: {rel}";
        if (new FileInfo(full).LinkTarget != null) return "Fehler: Verknüpfungen werden nicht gelesen.";
        string? content = FileTools.ReadText(full, out long size);
        if (content == null) return $"{rel} ist keine Textdatei ({FileTools.Size(size)}).";
        return content.Length > MaxFileChars ? content[..MaxFileChars] + "\n… (gekürzt)" : content;
    }

    private static JsonObject Enum(string description, List<Skill> skills) => new()
    {
        ["type"] = "string", ["description"] = description,
        ["enum"] = new JsonArray(skills.Select(s => (JsonNode)JsonValue.Create(s.Name)!).ToArray()),
    };

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name, ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            },
        },
    };
}
