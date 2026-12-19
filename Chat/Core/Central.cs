using System.Text;

namespace Local_AI_Chat;

/// <summary>
/// Wissen der Bereiche (<see cref="Area"/>, KI-OS): je Bereich ein Ordner mit AGENTS.md als Einstieg und weiteren .md-Dateien
/// (Wissen, Absprachen) sowie Skills in .agents/skills bzw. .claude/skills. Jeder Chat ist „Frei“ (ohne Wissen) oder gehört zu
/// genau einem Bereich und sieht nur dessen Ordner; im Projekt legt ihn das Projekt fest. Chats und Projekte lassen sich jederzeit
/// verschieben, die Oberfläche fragt nur nach, wenn Inhalte aus „Nur lokale KI“ zu externen Anbietern gelangen könnten
/// (<see cref="Leaks"/>, Entscheidungen des Nutzers 18.12.2026). Ein Projekt ist ein beliebiger Ordner mit eigener AGENTS.md;
/// mit Bereich gelten beide, das Projekt hat Vorrang.
/// </summary>
internal static class Central
{
    public const string EntryFile = "AGENTS.md";

    /// <summary>Wert im Feld „Hub“ für „Frei“ (ohne Bereich); sonst steht dort die ID des Bereichs.</summary>
    public const string Anonymous = "anonymous";

    /// <summary>Name des Projektordners in den Datei-Werkzeugen (Pfade beginnen damit).</summary>
    public static string ProjectName => Lang.T("location.project");
    /// <summary>Höchstens so viele Zeichen je AGENTS.md in der Systemanweisung.</summary>
    private const int MaxInstructionChars = 40_000;

    /// <summary>Skill-Ordner innerhalb eines Bereichs, eines Projekts oder des Benutzerordners; in den ersten wird geschrieben.</summary>
    public static readonly string[] SkillFolders = { Path.Combine(".agents", "skills"), Path.Combine(".claude", "skills") };

    /// <summary>Gemeinsamer Ordner der Standard-Ordner der Bereiche und der allgemeinen Skills im Datenordner.</summary>
    public static string HubFolder => Path.Combine(Settings.DataFolder, "hub");

    /// <summary>Unbekannter oder gelöschter Bereich, leer = Frei.</summary>
    public static string Normalize(string? hub) => Areas.Find(hub) != null ? hub! : Anonymous;

    /// <summary>
    /// Bezeichnung für die Oberfläche und die Skill-Herkunft: Symbol und Name, sonst „Chat“. Linien-Symbole („lucide:…“)
    /// entfallen im Text, Emojis stehen davor.
    /// </summary>
    public static string Label(string hub) => Areas.Find(hub) is Area a
        ? (a.Icon.StartsWith("lucide:", StringComparison.Ordinal) ? a.Name : $"{a.Icon} {a.Name}").Trim()
        : Lang.T("hub.anonymous");

    /// <summary>Name des eingebauten Skills zum Einrichten der AGENTS.md (je Sprache).</summary>
    public static string SetupSkillName => Lang.T("skill.agentsSetup.name");

    /// <summary>
    /// Name des Wissensordners in den Datei-Werkzeugen und im Dateibereich (Pfade beginnen damit): „Wissen“ bzw. „Knowledge“ –
    /// ein Chat hat höchstens einen Bereich (Nutzer 18.12.2026).
    /// </summary>
    public static string Name(string hub) => Lang.T("location.knowledge");

    /// <summary>Bereich eines Chats: im Projekt der des Projekts, sonst der des Chats.</summary>
    public static string HubOf(Conversation? chat, Project? project) => project != null ? project.HubOrDefault : Normalize(chat?.Hub);

    /// <summary>Im Bereich sind nur lokale Modelle erlaubt (Frei und Projekte ohne Bereich: alle).</summary>
    public static bool LocalOnly(string hub) => Areas.Find(hub) is Area a && !a.External;

    /// <summary>Könnten Inhalte aus einem Bereich „Nur lokale KI“ beim Verschieben zu externen Anbietern gelangen?</summary>
    public static bool Leaks(string from, string to) => LocalOnly(from) && !LocalOnly(to);

    /// <summary>Bereich in der Eingabeleiste gesperrt: im Projekt (legt das Projekt fest).</summary>
    public static bool IsLocked(Conversation c, Project? project) => project != null;

    /// <summary>Wissensordner eines Bereichs (eingestellter Pfad, sonst hub\&lt;ID&gt;); Frei: null.</summary>
    public static string? Root(Settings settings, string hub) =>
        Areas.Find(hub) is Area a ? Resolve(a.Path, Path.Combine(HubFolder, a.Id)) : null;

    /// <summary>Ordner der allgemeinen Skills (gelten in allen Chats, auch freien).</summary>
    public static string SharedSkillsRoot(Settings settings) => Resolve(settings.SharedSkillsFolder, Path.Combine(HubFolder, SkillFolders[0]));

    private static string Resolve(string path, string fallback)
    {
        path = path.Trim();
        if (path.Length == 0) return fallback;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path))); }
        catch { return fallback; }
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
            return text.Length > MaxInstructionChars ? text[..MaxInstructionChars] + "\n" + Lang.T("common.shortened") : text;
        }
        catch (Exception ex) { AppLog.Error(ex); return null; }
    }

    /// <summary>
    /// Wissensordner des Bereichs und Projektordner als Orte für die Datei-Werkzeuge, immer mit Vollzugriff. Der Projektordner
    /// ohne Rückfrage beim Anlegen und Ändern (Entscheidung des Nutzers 11.12.2026), der Wissensordner nur bei „KI schreibt selbst“;
    /// bei „KI schlägt vor“ fragt jede Änderung dort nach (<see cref="GrantedLocation.Confirm"/>, Nutzer 18.12.2026). Löschen folgt
    /// dem Modus des Chats. Frei: kein Wissensordner.
    /// </summary>
    public static List<GrantedLocation> Grants(Settings settings, string hub, Project? project)
    {
        var list = new List<GrantedLocation>();
        if (Root(settings, hub) is string root)
        {
            try { Directory.CreateDirectory(root); } catch { }
            bool auto = Areas.Find(hub)?.MemoryAuto == true;
            if (Directory.Exists(root))
                list.Add(new GrantedLocation(new Location { Id = "central", Name = Name(hub), Path = root }, true, root, Trusted: auto, Confirm: !auto));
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
            text.Append("\n\n" + Lang.T("central.hub", Areas.Find(hub)!.Name, name, root) + " ");
            if (ReadEntry(root) is string central)
                text.Append(Lang.T("central.entry", EntryFile) + $"\n\n<agents_md ort=\"{name}\">\n{central}\n</agents_md>");
            else { text.Append(Lang.T("central.noEntry", EntryFile)); missing.Add($"{name}/{EntryFile}"); }
        }
        if (project != null)
        {
            text.Append("\n\n" + Lang.T("central.project", project.Name, ProjectName, project.Path) + " ");
            if (Projects.RootOf(project) == null) text.Append(Lang.T("central.projectOffline"));
            else if (ReadEntry(project.Path) is string own)
                text.Append(Lang.T("central.projectEntry", EntryFile) + $"\n\n<agents_md ort=\"{ProjectName}\">\n{own}\n</agents_md>");
            else { text.Append(Lang.T("central.noEntry", EntryFile)); missing.Add($"{ProjectName}/{EntryFile}"); }
            if (root != null) text.Append("\n\n" + Lang.T("central.projectWins"));
        }
        if (root == null && project == null)
            return "\n\n" + Lang.T("central.anonymous");
        string where = Lang.T(root != null && project != null ? "central.where.both" : root != null ? "central.where.hub" : "central.where.project");
        text.Append("\n\n" + Lang.T("central.knowledge", where, EntryFile));
        if (root != null && Areas.Find(hub)?.MemoryAuto != true) text.Append(" " + Lang.T("central.memory.suggest"));
        string how = setupSkill ? Lang.T("central.how.skill", SetupSkillName) : Lang.T("central.how.ask");
        if (missing.Count > 0)
            text.Append("\n\n" + Lang.T("central.missing", string.Join(", ", missing), how));
        else if (setupSkill)
            text.Append("\n\n" + Lang.T("central.change", EntryFile, SetupSkillName));
        return text.ToString();
    }
}
