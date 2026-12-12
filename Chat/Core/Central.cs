using System.Text;

namespace Local_AI_Chat;

/// <summary>
/// Zentralen (KI-OS): je ein Ordner mit AGENTS.md als Einstieg und weiteren .md-Dateien (Wissen, Absprachen) sowie Skills in
/// .agents/skills bzw. .claude/skills. Es gibt zwei getrennte Zentralen, „Work“ und „Privat“; jeder Chat gehört zu genau einem
/// Bereich: Work, Privat oder Anonym (ohne Zentrale). Ein Chat sieht nur die Zentrale seines Bereichs. Der Bereich ist ab der
/// ersten Nachricht fest, nur Anonym kann noch zu Work oder Privat werden (<see cref="CanChange"/>); im Projekt legt ihn das Projekt fest. Neue Chats sind anonym (Entscheidungen des Nutzers 12.12.2026).
/// Ohne eigenen Pfad liegen die Zentralen im Datenordner unter hub\work und hub\private – Einstellungen und Verläufe bleiben so
/// für die KI tabu. Ein Projekt ist ein beliebiger Ordner mit eigener AGENTS.md; mit Zentrale gelten beide, das Projekt hat Vorrang.
/// </summary>
internal static class Central
{
    public const string EntryFile = "AGENTS.md";

    /// <summary>Bereiche eines Chats bzw. Projekts (Werte in den JSON-Dateien).</summary>
    public const string Work = "work";
    public const string Private = "private";
    public const string Anonymous = "anonymous";

    /// <summary>Name des Projektordners in den Datei-Werkzeugen (Pfade beginnen damit).</summary>
    public const string ProjectName = "Projekt";
    /// <summary>Höchstens so viele Zeichen je AGENTS.md in der Systemanweisung.</summary>
    private const int MaxInstructionChars = 40_000;

    /// <summary>Skill-Ordner innerhalb einer Zentrale, eines Projekts oder des Benutzerordners; in den ersten wird geschrieben.</summary>
    public static readonly string[] SkillFolders = { Path.Combine(".agents", "skills"), Path.Combine(".claude", "skills") };

    /// <summary>Gemeinsamer Ordner der Standard-Zentralen und der allgemeinen Skills im Datenordner.</summary>
    public static string HubFolder => Path.Combine(Settings.DataFolder, "hub");

    /// <summary>Unbekannt oder leer = anonym.</summary>
    public static string Normalize(string? hub) => hub is Work or Private ? hub : Anonymous;

    /// <summary>Bezeichnung für die Oberfläche und die Skill-Herkunft.</summary>
    public static string Label(string hub) => hub switch { Work => "Work", Private => "Privat", _ => "Anonym" };

    /// <summary>Name der Zentrale in den Datei-Werkzeugen (Pfade beginnen damit): „work“ bzw. „private“.</summary>
    public static string Name(string hub) => hub;

    /// <summary>Bereich eines Chats: im Projekt der des Projekts, sonst der des Chats.</summary>
    public static string HubOf(Conversation? chat, Project? project) => project != null ? project.HubOrDefault : Normalize(chat?.Hub);

    /// <summary>
    /// Darf der Chat in diesen Bereich wechseln? Vor der ersten Nachricht immer; danach nur von Anonym zu Work oder Privat –
    /// ein anonymer Chat kennt keine Zentrale, also gelangt nichts von einem Bereich in den anderen (Nutzer 12.12.2026).
    /// </summary>
    public static bool CanChange(Conversation c, string hub) =>
        c.Messages.Count == 0 || (Normalize(c.Hub) == Anonymous && Normalize(hub) != Anonymous);

    /// <summary>Bereich in der Eingabeleiste gesperrt: im Projekt (legt das Projekt fest) und bei Work/Privat nach der ersten Nachricht.</summary>
    public static bool IsLocked(Conversation c, Project? project) =>
        project != null || (c.Messages.Count > 0 && Normalize(c.Hub) != Anonymous);

    /// <summary>Ordner der Zentrale eines Bereichs (eingestellter Pfad, sonst hub\work bzw. hub\private); anonym: null.</summary>
    public static string? Root(Settings settings, string hub) => Normalize(hub) switch
    {
        Work => Resolve(settings.WorkFolder, Path.Combine(HubFolder, "work")),
        Private => Resolve(settings.PrivateFolder, Path.Combine(HubFolder, "private")),
        _ => null,
    };

    /// <summary>Ordner der allgemeinen Skills (gelten in allen Chats, auch anonymen).</summary>
    public static string SharedSkillsRoot(Settings settings) => Resolve(settings.SharedSkillsFolder, Path.Combine(HubFolder, SkillFolders[0]));

    /// <summary>Gilt der Standardordner (kein eigener Pfad angegeben)?</summary>
    public static bool IsDefault(Settings settings, string hub) => (hub == Work ? settings.WorkFolder : settings.PrivateFolder).Trim().Length == 0;

    private static string Resolve(string path, string fallback)
    {
        path = path.Trim();
        if (path.Length == 0) return fallback;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path))); }
        catch { return fallback; }
    }

    /// <summary>
    /// Einmal beim Start: Die bisherige eine Zentrale wird „Privat“. Mit eigenem Pfad wird dieser zum Pfad von Privat. Lag sie
    /// im Standardordner hub, kommt ihr Inhalt nach hub\private; hub\.agents\skills bleibt und sind nun die allgemeinen Skills.
    /// </summary>
    public static void Migrate(Settings settings)
    {
        if (settings.CentralFolder.Trim().Length > 0)
        {
            if (settings.PrivateFolder.Trim().Length == 0) settings.PrivateFolder = settings.CentralFolder.Trim();
            settings.CentralFolder = "";
            settings.Save();
            return;
        }
        string target = Path.Combine(HubFolder, "private");
        try
        {
            if (!Directory.Exists(HubFolder) || Directory.Exists(target)) return;
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".agents", ".claude", "work", "private" };
            var old = Directory.EnumerateFileSystemEntries(HubFolder).Where(e => !keep.Contains(Path.GetFileName(e))).ToList();
            if (old.Count == 0) return;
            Directory.CreateDirectory(target);
            foreach (string e in old)
            {
                string to = Path.Combine(target, Path.GetFileName(e));
                if (Directory.Exists(e)) Directory.Move(e, to); else File.Move(e, to);
            }
            AppLog.Info($"Zentrale nach {target} verschoben ({old.Count} Einträge).");
        }
        catch (Exception ex) { AppLog.Error(ex); }
    }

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

    /// <summary>
    /// Zentrale des Bereichs und Projektordner als Orte für die Datei-Werkzeuge: immer mit Vollzugriff und ohne Rückfrage beim
    /// Anlegen und Ändern (der Hauptagent pflegt dort selbst sein Wissen, Entscheidung des Nutzers 11.12.2026). Löschen folgt dem
    /// Modus des Chats. Anonym: keine Zentrale.
    /// </summary>
    public static List<GrantedLocation> Grants(Settings settings, string hub, Project? project)
    {
        var list = new List<GrantedLocation>();
        if (Root(settings, hub) is string root)
        {
            try { Directory.CreateDirectory(root); } catch { }
            if (Directory.Exists(root)) list.Add(new GrantedLocation(new Location { Id = "central", Name = Name(hub), Path = root }, true, root, Trusted: true));
        }
        if (project != null && Projects.RootOf(project) is string folder)
            list.Add(new GrantedLocation(new Location { Id = "project", Name = ProjectName, Path = folder }, true, folder, Trusted: true));
        return list;
    }

    /// <summary>
    /// Abschnitt für die Systemanweisung: Zentrale des Bereichs und Projekt mit ihrer AGENTS.md. Fehlt eine, wird die Einrichtung
    /// angeboten. Anonym ohne Projekt: nur der Hinweis, dass nichts über den Nutzer bekannt ist und nichts gespeichert wird.
    /// </summary>
    /// <param name="setupSkill">Der Skill „AGENTS.md einrichten“ steht zur Verfügung (nicht ausgeschaltet).</param>
    public static string Prompt(Settings settings, string hub, Project? project, bool setupSkill)
    {
        var text = new StringBuilder();
        var missing = new List<string>();
        string? root = Root(settings, hub);
        if (root != null)
        {
            string name = Name(hub);
            text.Append($"\n\n# Zentrale „{Label(hub)}“\nDie Zentrale ist der Ordner, in dem das Wissen des Nutzers für diesen Bereich als Markdown liegt (Pfade beginnen mit „{name}/“, {root}). ");
            if (ReadEntry(root) is string central)
                text.Append($"Ihre {EntryFile}:\n\n<agents_md ort=\"{name}\">\n{central}\n</agents_md>");
            else { text.Append($"Eine {EntryFile} gibt es dort noch nicht."); missing.Add($"{name}/{EntryFile}"); }
        }
        if (project != null)
        {
            text.Append($"\n\n# Projekt „{project.Name}“\nDer Projektordner (Pfade beginnen mit „{ProjectName}/“, {project.Path}). ");
            if (Projects.RootOf(project) == null) text.Append("Der Ordner ist gerade nicht erreichbar.");
            else if (ReadEntry(project.Path) is string own)
                text.Append($"Seine {EntryFile}:\n\n<agents_md ort=\"{ProjectName}\">\n{own}\n</agents_md>");
            else { text.Append($"Eine {EntryFile} gibt es dort noch nicht."); missing.Add($"{ProjectName}/{EntryFile}"); }
            if (root != null) text.Append("\n\nWidersprechen sich Projekt und Zentrale, gilt das Projekt.");
        }
        if (root == null && project == null)
            return "\n\n# Anonymer Chat\nDieser Chat hat keine Zentrale: Über den Nutzer ist nichts bekannt, und du speicherst nichts über ihn.";
        string where = root != null && project != null ? "das Projekt bzw. die Zentrale" : root != null ? "die Zentrale" : "das Projekt";
        text.Append("\n\n# Wissen pflegen\nWas in künftigen Chats nützt (Vorlieben, Fakten über den Nutzer und seine Vorhaben, Absprachen), " +
                    $"schreibst du mit den files_-Werkzeugen als Markdown in {where}" +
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
