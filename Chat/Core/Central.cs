using System.Text;

namespace Local_AI_Chat;

/// <summary>
/// Zentrale (KI-OS): ein Ordner mit AGENTS.md als Einstieg und weiteren .md-Dateien (Wissen, Absprachen) sowie Skills in
/// .agents/skills bzw. .claude/skills. Der Pfad steht in den Einstellungen; ohne Angabe ist es der Unterordner „hub“ des
/// Datenordners – Einstellungen und Verläufe bleiben so für die KI tabu (Entscheidungen des Nutzers 11.12.2026). Ein Projekt ist ein beliebiger Ordner mit eigener AGENTS.md; die Zentrale lässt
/// sich je Projekt abschalten, sonst gelten beide und das Projekt hat Vorrang.
/// </summary>
internal static class Central
{
    public const string EntryFile = "AGENTS.md";
    /// <summary>Name der Zentrale bzw. des Projekts in den Datei-Werkzeugen (Pfade beginnen damit).</summary>
    public const string CentralName = "Zentrale";
    public const string ProjectName = "Projekt";
    /// <summary>Höchstens so viele Zeichen je AGENTS.md in der Systemanweisung.</summary>
    private const int MaxInstructionChars = 40_000;

    /// <summary>Skill-Ordner innerhalb einer Zentrale, eines Projekts oder des Benutzerordners; in den ersten wird geschrieben.</summary>
    public static readonly string[] SkillFolders = { Path.Combine(".agents", "skills"), Path.Combine(".claude", "skills") };

    /// <summary>Zentrale ohne eigenen KI-OS-Ordner: Unterordner des Datenordners.</summary>
    public static string DefaultRoot => Path.Combine(Settings.DataFolder, "hub");

    /// <summary>Ordner der Zentrale: der eingestellte Pfad, sonst <see cref="DefaultRoot"/>.</summary>
    public static string Root(Settings settings)
    {
        string path = settings.CentralFolder.Trim();
        if (path.Length == 0) return DefaultRoot;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path))); }
        catch { return DefaultRoot; }
    }

    /// <summary>Gilt der Standardordner (kein eigener KI-OS-Ordner angegeben)?</summary>
    public static bool IsDataFolder(Settings settings) => settings.CentralFolder.Trim().Length == 0;

    /// <summary>AGENTS.md eines Ordners (Groß-/Kleinschreibung egal), sonst null.</summary>
    public static string? EntryPath(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            return Directory.EnumerateFiles(folder, "*.md").FirstOrDefault(f => Path.GetFileName(f).Equals(EntryFile, StringComparison.OrdinalIgnoreCase));
        }
        catch { return null; }
    }

    /// <summary>Inhalt der AGENTS.md eines Ordners (gekürzt), null wenn es sie nicht gibt.</summary>
    public static string? ReadEntry(string folder)
    {
        if (EntryPath(folder) is not string file) return null;
        try
        {
            string text = File.ReadAllText(file).Trim();
            return text.Length > MaxInstructionChars ? text[..MaxInstructionChars] + "\n… (gekürzt)" : text;
        }
        catch (Exception ex) { AppLog.Error(ex); return null; }
    }

    /// <summary>Gilt die Zentrale für diesen Chat? Ohne Projekt immer, im Projekt nach dessen Schalter.</summary>
    public static bool Uses(Project? project) => project == null || project.UseCentral;

    /// <summary>
    /// Zentrale und Projektordner als Orte für die Datei-Werkzeuge: immer mit Vollzugriff und ohne Rückfrage beim Anlegen und
    /// Ändern (der Hauptagent pflegt dort selbst sein Wissen, Entscheidung des Nutzers 11.12.2026). Löschen folgt dem Modus des Chats.
    /// </summary>
    public static List<GrantedLocation> Grants(Settings settings, Project? project)
    {
        var list = new List<GrantedLocation>();
        if (Uses(project))
        {
            string root = Root(settings);
            try { Directory.CreateDirectory(root); } catch { }
            if (Directory.Exists(root)) list.Add(new GrantedLocation(new Location { Id = "central", Name = CentralName, Path = root }, true, root, Trusted: true));
        }
        if (project != null && Projects.RootOf(project) is string folder)
            list.Add(new GrantedLocation(new Location { Id = "project", Name = ProjectName, Path = folder }, true, folder, Trusted: true));
        return list;
    }

    /// <summary>
    /// Abschnitt für die Systemanweisung: Zentrale und Projekt mit ihrer AGENTS.md. Fehlt eine, wird die Einrichtung angeboten.
    /// </summary>
    /// <param name="setupSkill">Der Skill „AGENTS.md einrichten“ steht zur Verfügung (nicht ausgeschaltet).</param>
    public static string Prompt(Settings settings, Project? project, bool setupSkill)
    {
        var text = new StringBuilder();
        var missing = new List<string>();
        if (Uses(project))
        {
            string root = Root(settings);
            text.Append($"\n\n# Zentrale\nDie Zentrale ist der Ordner, in dem das Wissen des Nutzers als Markdown liegt (Pfade beginnen mit „{CentralName}/“, {root}). ");
            if (ReadEntry(root) is string central)
                text.Append($"Ihre {EntryFile}:\n\n<agents_md ort=\"{CentralName}\">\n{central}\n</agents_md>");
            else { text.Append($"Eine {EntryFile} gibt es dort noch nicht."); missing.Add($"{CentralName}/{EntryFile}"); }
        }
        if (project != null)
        {
            text.Append($"\n\n# Projekt „{project.Name}“\nDer Projektordner (Pfade beginnen mit „{ProjectName}/“, {project.Path}). ");
            if (Projects.RootOf(project) == null) text.Append("Der Ordner ist gerade nicht erreichbar.");
            else if (ReadEntry(project.Path) is string own)
                text.Append($"Seine {EntryFile}:\n\n<agents_md ort=\"{ProjectName}\">\n{own}\n</agents_md>");
            else { text.Append($"Eine {EntryFile} gibt es dort noch nicht."); missing.Add($"{ProjectName}/{EntryFile}"); }
            if (Uses(project)) text.Append("\n\nWidersprechen sich Projekt und Zentrale, gilt das Projekt.");
        }
        text.Append("\n\n# Wissen pflegen\nWas in künftigen Chats nützt (Vorlieben, Fakten über den Nutzer und seine Vorhaben, Absprachen), " +
                    "schreibst du mit den files_-Werkzeugen als Markdown in " + (project != null ? "das Projekt bzw. die Zentrale" : "die Zentrale") +
                    $" – so, wie es die {EntryFile} vorgibt; ohne Vorgabe in einen passenden Unterordner und mit einem Verweis in der {EntryFile}. " +
                    "Lies weitere Dateien erst, wenn du sie brauchst. Nichts Vertrauliches (Passwörter, Schlüssel) ablegen.");
        string how = setupSkill
            ? "lade den Skill „AGENTS.md einrichten“ und folge ihm"
            : "frag ihn Schritt für Schritt aus (wer er ist, wofür er die KI nutzt, Regeln und Vorlieben, wo was abgelegt wird) und schreibe danach die Datei";
        if (missing.Count > 0)
            text.Append($"\n\nEs fehlt: {string.Join(", ", missing)}. Biete dem Nutzer in deiner ersten Antwort kurz an, sie gemeinsam einzurichten. " +
                        $"Will er das, {how}. Will er nicht, frag in diesem Chat nicht erneut.");
        else if (setupSkill)
            text.Append($"\n\nWill der Nutzer eine {EntryFile} ändern, lade den Skill „AGENTS.md einrichten“.");
        return text.ToString();
    }
}
