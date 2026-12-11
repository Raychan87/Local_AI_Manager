using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Chat;

/// <summary>Wann der Chat vor einer Aktion nachfragt (je Chat in der Eingabeleiste).</summary>
internal static class PermissionModes
{
    /// <summary>Fragt bei Erstellen, Schreiben, Umbenennen, Löschen und Befehlen.</summary>
    public const string AskChanges = "askChanges";
    /// <summary>Fragt nur beim Löschen und bei Befehlen.</summary>
    public const string AskDelete = "askDelete";
    /// <summary>Fragt nur bei Befehlen.</summary>
    public const string AskCommands = "askCommands";
    /// <summary>Fragt nie.</summary>
    public const string Yolo = "yolo";

    public static string Normalize(string? mode) => mode is AskDelete or AskCommands or Yolo ? mode : AskChanges;
}

/// <summary>
/// Ein für den Chat freigegebener Ort mit vollem Pfad. Trusted: Zentrale bzw. Projektordner – Anlegen, Ändern und Verschieben
/// ohne Rückfrage (Löschen und Befehle folgen weiter dem Modus des Chats).
/// </summary>
internal sealed record GrantedLocation(Location Location, bool Write, string Root, bool Trusted = false);

/// <summary>
/// Eine Datei-Aktion der KI: für die Rückfrage (was sie vorhat) und für „Geändert“ im Dateibereich (was sie getan hat).
/// Inhalte nur bei Textdateien bis <see cref="FileTools.MaxPreviewChars"/> Zeichen, sonst null.
/// </summary>
internal sealed class FileChange
{
    public string Id { get; set; } = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
    public DateTime Time { get; set; } = DateTime.Now;
    /// <summary>create | write | folder | move | delete | command</summary>
    public string Kind { get; set; } = "";
    /// <summary>Pfad „Ort/relativ“ (Befehl: Ordner, in dem er läuft).</summary>
    public string Path { get; set; } = "";
    /// <summary>Verschieben: neuer Pfad.</summary>
    public string? Target { get; set; }
    /// <summary>Inhalt vorher (ändern, überschreiben, löschen).</summary>
    public string? Before { get; set; }
    /// <summary>Inhalt nachher (anlegen, ändern); Befehl: der Befehl.</summary>
    public string? After { get; set; }
    /// <summary>Zusatz, z. B. Größe, Anzahl der Einträge, „zu groß für die Vorschau“.</summary>
    public string? Detail { get; set; }
    /// <summary>Befehl: powershell oder bash.</summary>
    public string? Shell { get; set; }
}

/// <summary>
/// Datei-Werkzeuge für das Modell, beschränkt auf die für den Chat freigegebenen Ordner: auflisten, lesen, suchen,
/// schreiben, ersetzen, Ordner anlegen, umbenennen/verschieben, löschen (in den Papierkorb) und – wenn eingeschaltet –
/// Befehle ausführen (PowerShell bzw. bash). Pfade beginnen mit dem Namen des Ortes („Projekte/src/main.cs“); alles
/// außerhalb der Orte wird abgelehnt, auch über Verknüpfungen. Befehle selbst lassen sich nicht auf den Ordner
/// beschränken – deshalb fragt der Chat bei ihnen außer im YOLO-Modus immer nach.
/// </summary>
internal sealed class FileTools
{
    private const int MaxReadChars = 60_000;
    private const int MaxOutputChars = 20_000;
    private const int MaxListEntries = 500;
    private const int MaxSearchResults = 200;
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", ".vs" };
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly List<GrantedLocation> grants;
    private readonly bool commands;
    private readonly string mode;
    private readonly Func<string, FileChange, CancellationToken, Task<bool>> confirm;
    private readonly Action<FileChange>? changed;
    /// <summary>Wurden in diesem Chat Web-Inhalte gelesen? Geteilt mit den Kopien für Sub-Agenten (<see cref="ReadOnly"/>).</summary>
    private WebMark web = new();

    private sealed class WebMark { public volatile bool Read; }

    /// <summary>
    /// Web-Inhalte sind im Verlauf: ab jetzt fragt der Chat vor jedem Befehl und jeder Änderung außerhalb „Ausgabe“ nach,
    /// auch im YOLO-Modus (Schutz vor versteckten Anweisungen, Entscheidung des Nutzers 11.12.2026).
    /// </summary>
    public void MarkWeb() => web.Read = true;

    /// <summary>Höchstens so viele Zeichen je Inhalt in Rückfrage und „Geändert“.</summary>
    public const int MaxPreviewChars = 1_000_000;

    /// <param name="confirm">Rückfrage an den Nutzer (Titel, geplante Aktion) – true = erlaubt.</param>
    /// <param name="changed">Nach einer ausgeführten Aktion (für „Geändert“).</param>
    public FileTools(List<GrantedLocation> grants, bool commands, string mode, Func<string, FileChange, CancellationToken, Task<bool>> confirm,
                     Action<FileChange>? changed = null)
    {
        this.grants = grants;
        this.commands = commands;   // auch ohne freigegebenen Ordner (Arbeitsordner dann der Benutzerordner)
        this.mode = PermissionModes.Normalize(mode);
        this.confirm = confirm;
        this.changed = changed;
    }

    /// <summary>Freigaben eines Chats auflösen (unbekannte oder nicht vorhandene Orte entfallen).</summary>
    public static List<GrantedLocation> Grants(IEnumerable<FolderGrant> folders, List<Location> locations)
    {
        var list = new List<GrantedLocation>();
        foreach (FolderGrant f in folders)
        {
            Location? l = locations.FirstOrDefault(x => x.Id == f.LocationId);
            if (l == null || l.Path.Trim().Length == 0) continue;
            try
            {
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(l.Path.Trim()));
                if (Directory.Exists(root) && !list.Any(x => x.Location.Id == l.Id)) list.Add(new GrantedLocation(l, f.Write, root));
            }
            catch { }
        }
        return list;
    }

    public bool Active => grants.Count > 0 || commands;

    /// <summary>Gibt es einen Ort mit diesem Namen (z. B. „Ausgabe“)?</summary>
    public bool HasLocation(string name) => grants.Any(g => g.Location.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Das Modell versteht Bilder: files_view anbieten (Seiten von PDFs, Bilder in Dokumenten, Bilddateien).</summary>
    public bool Vision { get; set; }

    /// <summary>Höchstens so viele Bilder je files_view.</summary>
    public const int MaxViewImages = 10;

    /// <summary>Dieselben Ordner, nur lesend und ohne Befehle (für Sub-Agenten mit „nur lesen“).</summary>
    public FileTools ReadOnly() => new(grants.Select(g => g with { Write = false }).ToList(), false, mode, confirm, changed) { Vision = Vision, web = web };

    // ------------------------------------------------------------------ Beschreibung für das Modell

    public const string ViewTool = "files_view";
    /// <summary>Id des Ortes „Ausgabe“ (vom Chat angelegt, siehe ChatController.ChatGrants).</summary>
    public const string OutputLocationId = "output";
    public const string DocumentTool = "files_create_document";

    /// <summary>Werkzeuge, deren Datei als Dateikarte im Chat erscheint.</summary>
    public static bool CreatesOutput(string name) => name is "files_write" or DocumentTool;

    public static bool Handles(string name) => name.StartsWith("files_", StringComparison.Ordinal) || name == "run_command";

    public JsonArray Definitions()
    {
        if (grants.Count == 0) return commands ? new JsonArray { CommandTool() } : new JsonArray();
        var list = new JsonArray
        {
            Tool("files_list", "Listet Dateien und Ordner eines freigegebenen Ordners auf (mit Größe und Änderungsdatum).",
                 new() { ["path"] = Str("Ordner, beginnt mit dem Namen des Ortes, z. B. „Projekte“ oder „Projekte/src“"),
                         ["depth"] = Int("Wie tief in Unterordner (1–3, Standard 1)") }, "path"),
            Tool("files_read", "Liest eine Datei als Text mit Zeilennummern: Textdateien, dazu PDF (spaltentreu je Seite), Word, Excel, " +
                 "PowerPoint, OpenDocument, RTF und HTML (Tabellen als Markdown). Lange Dateien abschnittsweise mit start_line lesen.",
                 new() { ["path"] = Str("Datei, z. B. „Projekte/README.md“"), ["start_line"] = Int("Erste Zeile (ab 1)"),
                         ["max_lines"] = Int("Höchstens so viele Zeilen (Standard 600)") }, "path"),
            Tool("files_search", "Sucht Dateien nach Namen (Muster wie *.cs) und/oder Inhalt (Text, ohne Groß-/Kleinschreibung).",
                 new() { ["path"] = Str("Ordner, in dem gesucht wird"), ["name"] = Str("Namensmuster, z. B. *.md (leer = alle)"),
                         ["text"] = Str("Text, der in der Datei vorkommen soll (leer = egal)") }, "path"),
        };
        if (Vision)
            list.Add(Tool(ViewTool, "Zeigt dir Seiten einer PDF, Bilder aus Word/PowerPoint/Excel/OpenDocument oder eine Bilddatei als Bild. " +
                "Nutze es für Tabellen, Grafiken, Diagramme, Formulare, Scans und Fotos: Lies Zahlen am Bild ab und gleiche sie mit dem Text ab.",
                new() { ["path"] = Str("Datei"), ["pages"] = Str($"Seiten bzw. Bilder, z. B. „1-3,5“ (höchstens {MaxViewImages}; leer = die ersten)") }, "path"));
        if (grants.Any(g => g.Write))
        {
            list.Add(Tool("files_write", "Schreibt eine Textdatei (legt sie samt Ordnern an oder überschreibt sie komplett).",
                new() { ["path"] = Str("Datei"), ["content"] = Str("Vollständiger neuer Inhalt") }, "path", "content"));
            list.Add(Tool(DocumentTool, "Erzeugt ein Word-, Excel- oder PDF-Dokument (Endung .docx, .xlsx oder .pdf) aus Markdown: " +
                "Überschriften (#), Absätze, **fett**, *kursiv*, Listen (- bzw. 1.) und Tabellen (| … |). Excel: jede Tabelle wird ein " +
                "Tabellenblatt (Name = Überschrift davor), Zahlen ohne Tausendertrennzeichen schreiben (12,5 oder 12.5; „€“ und „%“ erlaubt), " +
                "dann rechnet Excel damit.",
                new() { ["path"] = Str("Datei mit Endung .docx, .xlsx oder .pdf"), ["content"] = Str("Inhalt als Markdown") }, "path", "content"));
            list.Add(Tool("files_replace", "Ersetzt einen Textabschnitt in einer Datei (für kleine Änderungen statt die Datei neu zu schreiben). " +
                "old_text muss genau einmal vorkommen (mit Leerzeichen und Einrückung), außer replace_all ist true.",
                new() { ["path"] = Str("Datei"), ["old_text"] = Str("Bisheriger Text"), ["new_text"] = Str("Neuer Text"),
                        ["replace_all"] = Bool("Alle Vorkommen ersetzen") }, "path", "old_text", "new_text"));
            list.Add(Tool("files_create_folder", "Legt einen Ordner an (auch mehrere Ebenen).", new() { ["path"] = Str("Ordner") }, "path"));
            list.Add(Tool("files_move", "Benennt eine Datei oder einen Ordner um oder verschiebt sie (auch zwischen freigegebenen Orten mit Vollzugriff).",
                new() { ["from"] = Str("Bisheriger Pfad"), ["to"] = Str("Neuer Pfad") }, "from", "to"));
            list.Add(Tool("files_delete", "Löscht eine Datei oder einen Ordner samt Inhalt (in den Papierkorb).", new() { ["path"] = Str("Datei oder Ordner") }, "path"));
        }
        if (commands) list.Add(CommandTool());
        return list;
    }

    /// <summary>run_command: unter Windows PowerShell oder cmd (Parameter shell), unter Linux bash.</summary>
    private JsonObject CommandTool()
    {
        string folder = grants.Any(g => g.Write)
            ? "Arbeitsordner, ein freigegebener Ordner mit Vollzugriff (Standard: der erste)"
            : "Arbeitsordner, ein vollständiger Pfad (Standard: der Benutzerordner)";
        var parameters = new JsonObject
        {
            ["command"] = Str("Der Befehl"), ["folder"] = Str(folder),
            ["timeout_seconds"] = Int("Abbruch nach so vielen Sekunden (Standard 120, höchstens 1800)"),
        };
        if (OperatingSystem.IsWindows())
        {
            parameters["shell"] = Str("„powershell“ (Standard) oder „cmd“ (Eingabeaufforderung, z. B. für .bat-Dateien)");
            return Tool("run_command", "Führt einen Befehl im Terminal aus (Windows: PowerShell oder cmd) und liefert die Ausgabe. Für Python: python … bzw. py …",
                parameters, "command");
        }
        return Tool("run_command", "Führt einen bash-Befehl im Terminal aus (Linux) und liefert die Ausgabe. Für Python: python3 …", parameters, "command");
    }

    /// <summary>Abschnitt für die Systemanweisung: welche Orte es gibt und was erlaubt ist.</summary>
    public string Prompt()
    {
        if (grants.Count == 0) return CommandPrompt().Trim();
        var text = new StringBuilder("Du hast Zugriff auf diese Ordner des Nutzers (Pfade in den files_-Werkzeugen beginnen mit dem Namen):");
        // Freigaben mit eigener AGENTS.md (Zentrale und Projekt stehen schon in der Systemanweisung): die KI liest sie selbst,
        // bevor sie dort arbeitet – sichtbar als Karte, Token nur bei Bedarf (Entscheidung des Nutzers 11.12.2026)
        var withEntry = new List<string>();
        foreach (GrantedLocation g in grants)
        {
            text.Append($"\n- {g.Location.Name}: {(g.Write ? "Vollzugriff" : "nur lesen")} ({g.Root})");
            if (!g.Trusted && Central.EntryPath(g.Root) is string entry) withEntry.Add($"{g.Location.Name}/{Path.GetFileName(entry)}");
        }
        text.Append("\nLies Dateien, bevor du sie änderst. Für kleine Änderungen files_replace statt files_write.");
        if (withEntry.Count > 0)
            text.Append($"\nDiese Ordner haben eigene Regeln: {string.Join(", ", withEntry)}. Lies die Datei mit files_read, bevor du in " +
                        "diesem Ordner etwas untersuchst oder änderst, und halte dich daran.");
        text.Append(CommandPrompt());
        return text.ToString();
    }

    private string CommandPrompt()
    {
        var text = new StringBuilder();
        if (commands) text.Append(OperatingSystem.IsWindows()
            ? " Mit run_command kannst du Befehle im Terminal ausführen: PowerShell (Standard) oder cmd (shell = „cmd“)."
            : " Mit run_command kannst du bash-Befehle im Terminal ausführen.");
        if (commands && !grants.Any(g => g.Write))
            text.Append(" Ohne freigegebenen Ordner läuft ein Befehl im Benutzerordner oder in dem Ordner, den du als folder (vollständiger Pfad) angibst.");
        if (mode != PermissionModes.Yolo)
            text.Append(" Manche Aktionen muss der Nutzer bestätigen; lehnt er ab, versuche es nicht auf anderem Weg.");
        return text.ToString();
    }

    // ------------------------------------------------------------------ Ausführen

    public async Task<string> RunAsync(string name, JsonObject args, CancellationToken ct)
    {
        try
        {
            return name switch
            {
                "files_list" => List(Str(args, "path"), Math.Clamp(Int(args, "depth") ?? 1, 1, 3)),
                "files_read" => Read(Str(args, "path"), Int(args, "start_line") ?? 1, Int(args, "max_lines") ?? 600),
                "files_search" => Search(Str(args, "path"), Str(args, "name"), Str(args, "text"), ct),
                "files_write" => await WriteAsync(Str(args, "path"), args["content"]?.ToString() ?? "", ct),
                "files_replace" => await ReplaceAsync(Str(args, "path"), args["old_text"]?.ToString() ?? "", args["new_text"]?.ToString() ?? "",
                                                      args["replace_all"] is JsonValue v && v.TryGetValue(out bool all) && all, ct),
                DocumentTool => await CreateDocumentAsync(Str(args, "path"), args["content"]?.ToString() ?? "", ct),
                "files_create_folder" => await CreateFolderAsync(Str(args, "path"), ct),
                "files_move" => await MoveAsync(Str(args, "from"), Str(args, "to"), ct),
                "files_delete" => await DeleteAsync(Str(args, "path"), ct),
                "run_command" => await RunCommandAsync(Str(args, "command"), Str(args, "folder"), Str(args, "shell"), Math.Clamp(Int(args, "timeout_seconds") ?? 120, 5, 1800), ct),
                _ => "Fehler: unbekanntes Werkzeug.",
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (ToolException ex) { return "Fehler: " + ex.Message; }
        catch (Exception ex) { AppLog.Error(ex); return "Fehler: " + ex.Message; }
    }

    internal sealed class ToolException(string message) : Exception(message);

    /// <summary>
    /// Bestätigung je nach Modus (nach change.Kind: create/folder, write/move, delete, command). In vertrauenswürdigen Orten
    /// (alle beteiligten <paramref name="places"/>) ohne Rückfrage außer beim Löschen.
    /// </summary>
    private async Task Allow(string title, FileChange change, CancellationToken ct, params GrantedLocation[] places)
    {
        // nach Web-Inhalten: Befehle und Änderungen außerhalb „Ausgabe“ immer bestätigen lassen, in jedem Modus
        bool inOutput = places.Length > 0 && places.All(g => g.Location.Id == OutputLocationId);
        if (web.Read && (change.Kind == "command" || !inOutput))
        {
            change.Detail = (change.Detail != null ? change.Detail + " · " : "") +
                            "Rückfrage zum Schutz: In diesem Chat wurden Webseiten gelesen, die versteckte Anweisungen enthalten könnten.";
            if (!await confirm(title, change, ct)) throw new ToolException("Der Nutzer hat das abgelehnt.");
            return;
        }
        if (places.Length > 0 && places.All(g => g.Trusted) && change.Kind is "create" or "write" or "folder" or "move") return;
        bool ask = mode switch
        {
            PermissionModes.Yolo => false,
            PermissionModes.AskCommands => change.Kind == "command",
            PermissionModes.AskDelete => change.Kind is "delete" or "command",
            _ => true,
        };
        if (ask && !await confirm(title, change, ct)) throw new ToolException("Der Nutzer hat das abgelehnt.");
    }

    /// <summary>Aktion ausgeführt: für „Geändert“ melden.</summary>
    private void Done(FileChange change)
    {
        change.Time = DateTime.Now;
        try { changed?.Invoke(change); } catch { }
    }

    /// <summary>Inhalt für Rückfrage/„Geändert“: null bei Binärdateien oder zu groß (dann Hinweis in Detail).</summary>
    private static string? Content(string? text, FileChange change)
    {
        if (text == null) return null;
        if (text.Length <= MaxPreviewChars) return text;
        change.Detail = (change.Detail != null ? change.Detail + " · " : "") + "zu groß für die Vorschau";
        return null;
    }

    /// <summary>
    /// Pfad des Modells („Ort/Unterordner/Datei“) in einen vollen Pfad innerhalb eines freigegebenen Ortes auflösen.
    /// Abgelehnt: unbekannter Ort, Pfade außerhalb (.., Laufwerke, Verknüpfungen nach draußen), Schreiben ohne Vollzugriff.
    /// </summary>
    private (GrantedLocation Grant, string Full) Resolve(string path, bool write)
    {
        if (grants.Count == 0) throw new ToolException("Für diesen Chat ist kein Ordner freigegeben.");
        string raw = path.Trim();
        string p = raw.Replace('\\', '/').Trim('/');
        string first = p.Split('/')[0];
        GrantedLocation? g = grants.FirstOrDefault(x => x.Location.Name.Equals(first, StringComparison.OrdinalIgnoreCase));
        string rest;
        if (g != null) rest = p.Length > first.Length ? p[(first.Length + 1)..] : "";
        else if (Path.IsPathFullyQualified(raw)
                 && grants.FirstOrDefault(x => IsInside(x.Root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)))) is GrantedLocation byRoot)
        {
            g = byRoot;   // das Modell hat den vollen Pfad genommen; geprüft wird unten wie sonst auch
            rest = Path.GetRelativePath(byRoot.Root, Path.GetFullPath(raw));
            if (rest == ".") rest = "";
        }
        else throw new ToolException($"Unbekannter Ort „{first}“. Pfade beginnen mit einem dieser Namen: {string.Join(", ", grants.Select(x => x.Location.Name))}.");
        if (OperatingSystem.IsWindows() && rest.Contains(':')) throw new ToolException("Ungültiger Pfad.");
        if (write && !g.Write) throw new ToolException($"Für „{g.Location.Name}“ gibt es nur Lesezugriff.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(g.Root, rest)));
        if (!IsInside(g.Root, full)) throw new ToolException("Der Pfad liegt außerhalb des freigegebenen Ordners.");
        CheckLinks(g.Root, full);
        return (g, full);
    }

    private static bool IsInside(string root, string full) =>
        full.Equals(root, PathComparison) || full.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);

    /// <summary>Verknüpfungen (Symlinks, Junctions) auf dem Weg dürfen nicht aus dem Ort hinausführen.</summary>
    private static void CheckLinks(string root, string full)
    {
        string current = root;
        foreach (string part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists) return;
            if (info.LinkTarget == null) continue;
            FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target == null || !IsInside(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName))))
                throw new ToolException("Der Pfad führt über eine Verknüpfung aus dem freigegebenen Ordner hinaus.");
        }
    }

    // ------------------------------------------------------------------ Dateibereich der Oberfläche (der Nutzer, nicht die KI)

    /// <summary>Eintrag im Ordner-Baum des Dateibereichs.</summary>
    public sealed record Entry(string Name, string Path, bool Folder, long Size, bool Link);

    /// <summary>Inhalt eines Ordners („“ = die freigegebenen Orte); Ordner zuerst. Verknüpfungen werden angezeigt, nicht betreten.</summary>
    public List<Entry> Browse(string path)
    {
        if (path.Trim().Length == 0)
            return grants.Select(g => new Entry(g.Location.Name, g.Location.Name, true, 0, false)).ToList();
        var (g, full) = Resolve(path, false);
        if (!Directory.Exists(full)) throw new ToolException($"Ordner nicht gefunden: {path}");
        var list = new List<Entry>();
        foreach (string d in Directory.GetDirectories(full).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase))
            list.Add(new Entry(System.IO.Path.GetFileName(d), Show(g, d), true, 0, new DirectoryInfo(d).LinkTarget != null));
        foreach (string f in Directory.GetFiles(full).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase))
        {
            var info = new FileInfo(f);
            list.Add(new Entry(info.Name, Show(g, f), false, info.Length, info.LinkTarget != null));
        }
        return list;
    }

    /// <summary>Datei für den Dateibereich: Text (null = Binärdatei oder zu groß), Größe, ob der Chat dort schreiben darf.</summary>
    public (string? Text, long Size, bool Writable) Open(string path)
    {
        var (g, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException($"Datei nicht gefunden: {path}");
        string? text = ReadText(full, out long size);
        return (text != null && text.Length <= MaxPreviewChars ? text : null, size, g.Write);
    }

    /// <summary>Voller Pfad einer vorhandenen Datei (für Vorschau und „Mit Standardprogramm öffnen“).</summary>
    public string FullPath(string path)
    {
        var (_, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException($"Datei nicht gefunden: {path}");
        return full;
    }

    /// <summary>Datei aus dem Editor speichern (nur mit Vollzugriff); Zeilenenden und Kodierung der Datei bleiben.</summary>
    public async Task SaveAsync(string path, string content)
    {
        var (_, full) = Resolve(path, true);
        if (!File.Exists(full)) throw new ToolException($"Datei nicht gefunden: {path}");
        string? old = ReadText(full, out _);
        content = content.Replace("\r\n", "\n");
        if (old != null && old.Contains("\r\n")) content = content.Replace("\n", "\r\n");
        await File.WriteAllTextAsync(full, content, DetectEncoding(full));
    }

    // ---------------- Datei-Aktionen des Nutzers (Kontextmenü im Ordner-Baum): auch bei „Nur lesen“ – das gilt nur für die KI.
    // Grenzen wie bei der KI (nur innerhalb der freigegebenen Orte, keine Verknüpfungen nach draußen); nicht unter „Geändert“.

    /// <summary>Datei oder Ordner (nicht der freigegebene Ort selbst) für eine Aktion des Nutzers.</summary>
    private (GrantedLocation Grant, string Full, bool Folder) UserItem(string path)
    {
        var (g, full) = Resolve(path, false);
        bool folder = Directory.Exists(full);
        if (!folder && !File.Exists(full)) throw new ToolException($"Nicht gefunden: {path}");
        if (full.Equals(g.Root, PathComparison)) throw new ToolException("Der freigegebene Ordner selbst lässt sich hier nicht ändern.");
        return (g, full, folder);
    }

    /// <summary>Umbenennen im selben Ordner; Ergebnis: neuer Pfad („Ort/relativ“).</summary>
    public string UserRename(string path, string newName)
    {
        var (g, full, folder) = UserItem(path);
        newName = newName.Trim();
        if (newName.Length == 0 || newName is "." or ".." || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || newName.Contains('/') || newName.Contains('\\'))
            throw new ToolException($"Ungültiger Name: „{newName}“");
        string target = Path.Combine(Path.GetDirectoryName(full)!, newName);
        if (target == full) return Show(g, full);
        // nur Groß-/Kleinschreibung geändert: unter Windows ist das „dieselbe“ Datei
        bool sameItem = target.Equals(full, PathComparison);
        if (!sameItem && (File.Exists(target) || Directory.Exists(target))) throw new ToolException($"„{newName}“ gibt es dort schon.");
        if (folder) Directory.Move(full, target);
        else File.Move(full, target);
        return Show(g, target);
    }

    /// <summary>Kopie daneben: „Name - Kopie-1.ext“ (dann -2 …); Ordner samt Inhalt (Verknüpfungen darin werden nicht kopiert).</summary>
    public string UserDuplicate(string path)
    {
        var (g, full, folder) = UserItem(path);
        string dir = Path.GetDirectoryName(full)!;
        string name = Path.GetFileName(full);
        string stem = folder ? name : Path.GetFileNameWithoutExtension(name), ext = folder ? "" : Path.GetExtension(name);
        string target;
        int n = 1;
        do target = Path.Combine(dir, $"{stem} - Kopie-{n++}{ext}");
        while (File.Exists(target) || Directory.Exists(target));
        if (folder) CopyFolder(full, target);
        else File.Copy(full, target);
        return Show(g, target);
    }

    private static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string f in Directory.GetFiles(source))
            if (new FileInfo(f).LinkTarget == null) File.Copy(f, Path.Combine(target, Path.GetFileName(f)));
        foreach (string d in Directory.GetDirectories(source))
            if (new DirectoryInfo(d).LinkTarget == null) CopyFolder(d, Path.Combine(target, Path.GetFileName(d)));
    }

    /// <summary>In den Papierkorb (die Oberfläche hat vorher gefragt).</summary>
    public async Task UserDeleteAsync(string path)
    {
        var (_, full, folder) = UserItem(path);
        await Trash.MoveAsync(full, folder);
    }

    /// <summary>Pfad für Meldungen: „Ort/relativ“.</summary>
    private static string Show(GrantedLocation g, string full) =>
        (g.Location.Name + "/" + Path.GetRelativePath(g.Root, full).Replace('\\', '/')).TrimEnd('/', '.');

    private string List(string path, int depth)
    {
        var (g, full) = Resolve(path, false);
        if (!Directory.Exists(full)) throw new ToolException($"Ordner nicht gefunden: {path}");
        var lines = new List<string>();
        void Walk(string folder, int level, string indent)
        {
            IEnumerable<string> dirs, files;
            try
            {
                dirs = Directory.GetDirectories(folder).Order(StringComparer.OrdinalIgnoreCase);
                files = Directory.GetFiles(folder).Order(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) { lines.Add(indent + "(nicht lesbar: " + ex.Message + ")"); return; }
            foreach (string d in dirs)
            {
                if (lines.Count >= MaxListEntries) return;
                // Verknüpfungen (Symlinks, Junctions) nur zeigen, nicht betreten – sie können aus dem Ort hinausführen
                bool link = new DirectoryInfo(d).LinkTarget != null;
                lines.Add($"{indent}📁 {Path.GetFileName(d)}/" + (link ? "  (Verknüpfung)" : ""));
                if (level < depth && !link && !SkippedFolders.Contains(Path.GetFileName(d))) Walk(d, level + 1, indent + "  ");
            }
            foreach (string f in files)
            {
                if (lines.Count >= MaxListEntries) return;
                var info = new FileInfo(f);
                lines.Add($"{indent}{info.Name}  ({Size(info.Length)}, {info.LastWriteTime:yyyy-MM-dd HH:mm})");
            }
        }
        Walk(full, 1, "");
        if (lines.Count == 0) return $"{Show(g, full)}: leer";
        return Show(g, full) + ":\n" + string.Join("\n", lines) + (lines.Count >= MaxListEntries ? $"\n… (nach {MaxListEntries} Einträgen abgebrochen)" : "");
    }

    private string Read(string path, int start, int maxLines)
    {
        var (g, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException($"Datei nicht gefunden: {path}");
        string? text, kind = "";
        long size = new FileInfo(full).Length;
        if (Documents.Supports(full))
        {
            DocContent doc = Documents.Read(full);
            text = doc.Text;
            kind = $", {doc.Summary}" + (doc.Images.Count > 0 ? $", {doc.Images.Count} {(doc.Kind == "PDF" ? "Seitenbilder" : "Bilder")}" : "")
                 + (doc.PagesWithoutText.Count > 0 ? $"; ohne Text (Scan/Grafik): Seite {string.Join(", ", doc.PagesWithoutText)}" : "")
                 + (doc.Images.Count > 0 ? (Vision ? " – Tabellen/Grafiken mit files_view am Bild prüfen" : " – Bilder sieht dieses Modell nicht") : "");
        }
        else if (Documents.IsImageFile(full))
            return $"{Show(g, full)} ist ein Bild ({Size(size)})" + (Vision ? " – mit files_view ansehen." : "; dieses Modell versteht keine Bilder.");
        else if (Documents.IsOldOffice(full))
            return $"{Show(g, full)} ist ein altes Office-Format ({Size(size)}). Bitte den Nutzer, es als PDF oder im neuen Format (docx/xlsx/pptx) zu speichern.";
        else
        {
            text = ReadText(full, out size);
            if (text == null) return $"{Show(g, full)} ist keine Textdatei ({Size(size)}).";
        }
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        start = Math.Clamp(start, 1, Math.Max(1, lines.Length));
        maxLines = Math.Clamp(maxLines, 1, 5000);
        var result = new StringBuilder($"{Show(g, full)} ({lines.Length} Zeilen{kind})\n");
        int i = start - 1;
        for (; i < lines.Length && i < start - 1 + maxLines; i++)
        {
            if (result.Length > MaxReadChars) break;
            result.Append($"{i + 1,5}| {lines[i]}\n");
        }
        if (i < lines.Length) result.Append($"… weiter ab Zeile {i + 1} (start_line={i + 1})");
        return result.ToString();
    }

    /// <summary>files_view: Seiten bzw. Bilder einer Datei für das Modell (die Bilder hängt der ChatRunner an die Anfrage).</summary>
    public (string Text, List<ViewImage> Images) View(string path, string? pages)
    {
        var (g, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException($"Datei nicht gefunden: {path}");
        List<string> labels;
        if (Documents.IsImageFile(full)) labels = ["Bild"];
        else if (Documents.Supports(full)) labels = Documents.Read(full).Images.ToList();
        else throw new ToolException("Dieses Format lässt sich nicht als Bild ansehen (PDF, Office, OpenDocument oder Bilddateien).");
        if (labels.Count == 0) return ($"{Show(g, full)} enthält keine Bilder, die sich ansehen lassen.", new());
        List<int> wanted = Documents.ParsePages(pages, labels.Count, MaxViewImages).Take(MaxViewImages).ToList();
        if (wanted.Count == 0) return ($"Keine passende Seite. {Show(g, full)} hat {labels.Count} Seiten/Bilder.", new());
        var list = new List<ViewImage>();
        var skipped = new List<string>();
        foreach (int i in wanted)
        {
            byte[]? data = Documents.Image(full, i);
            string label = labels[i].Split(" · ")[0];
            if (data != null && Documents.IsReadableImage(data)) list.Add(new ViewImage { Path = full, Index = i, Label = $"{Show(g, full)}, {label}" });
            else skipped.Add(label);
        }
        string text = $"{Show(g, full)}: {list.Count} Bild(er) folgen als Bild ({string.Join(", ", list.Select(v => v.Label.Split(", ")[^1]))}); insgesamt {labels.Count}."
                      + (skipped.Count > 0 ? $" Nicht lesbar (Format): {string.Join(", ", skipped)}." : "");
        return (text, list);
    }

    private string Search(string path, string pattern, string text, CancellationToken ct)
    {
        var (g, full) = Resolve(path, false);
        if (!Directory.Exists(full)) throw new ToolException($"Ordner nicht gefunden: {path}");
        Regex? name = pattern.Trim().Length == 0 ? null
            : new Regex("^" + Regex.Escape(pattern.Trim()).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(full);
        while (pending.Count > 0 && results.Count < MaxSearchResults)
        {
            ct.ThrowIfCancellationRequested();
            string folder = pending.Pop();
            try
            {
                foreach (string d in Directory.GetDirectories(folder))
                    if (!SkippedFolders.Contains(Path.GetFileName(d)) && new DirectoryInfo(d).LinkTarget == null) pending.Push(d);
                foreach (string f in Directory.GetFiles(folder))
                {
                    if (results.Count >= MaxSearchResults) break;
                    if (name != null && !name.IsMatch(Path.GetFileName(f))) continue;
                    if (text.Length > 0)
                    {
                        if (new FileInfo(f).LinkTarget != null) continue;   // Datei-Verknüpfung: Inhalt kann außerhalb liegen
                        string? content = null;
                        if (Documents.Supports(f)) { try { content = Documents.Read(f).Text; } catch { } }
                        else if (new FileInfo(f).Length <= 2_000_000) content = ReadText(f, out _);
                        if (content == null) continue;
                        int at = content.IndexOf(text, StringComparison.OrdinalIgnoreCase);
                        if (at < 0) continue;
                        int line = content.AsSpan(0, at).Count('\n') + 1;
                        results.Add($"{Show(g, f)}:{line}: {content.Split('\n')[line - 1].Trim().Truncate(160)}");
                    }
                    else results.Add(Show(g, f));
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        if (results.Count == 0) return "Nichts gefunden.";
        return string.Join("\n", results) + (results.Count >= MaxSearchResults ? $"\n… (nach {MaxSearchResults} Treffern abgebrochen)" : "");
    }

    private async Task<string> WriteAsync(string path, string content, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        if (Directory.Exists(full)) throw new ToolException("Das ist ein Ordner.");
        bool exists = File.Exists(full);
        var change = new FileChange { Kind = exists ? "write" : "create", Path = Show(g, full) };
        change.Before = exists ? Content(ReadText(full, out _), change) : null;
        change.After = Content(content, change);
        await Allow((exists ? "Datei überschreiben: " : "Datei anlegen: ") + Show(g, full), change, ct, g);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content, new UTF8Encoding(false), ct);
        Done(change);
        return $"{(exists ? "Überschrieben" : "Angelegt")}: {Show(g, full)} ({Size(new FileInfo(full).Length)})";
    }

    private async Task<string> CreateDocumentAsync(string path, string content, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        if (Directory.Exists(full)) throw new ToolException("Das ist ein Ordner.");
        string ext = Path.GetExtension(full).ToLowerInvariant();
        if (!DocumentWriter.Supports(ext)) throw new ToolException("Endung .docx (Word), .xlsx (Excel) oder .pdf angeben.");
        if (content.Trim().Length == 0) throw new ToolException("content ist leer.");
        bool exists = File.Exists(full);
        var change = new FileChange { Kind = exists ? "write" : "create", Path = Show(g, full), Detail = DocumentWriter.KindName(ext) + " aus Markdown" };
        change.After = Content(content, change);
        await Allow((exists ? "Dokument überschreiben: " : "Dokument anlegen: ") + Show(g, full), change, ct, g);
        var (bytes, summary) = DocumentWriter.Create(ext, content, Path.GetFileNameWithoutExtension(full));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllBytesAsync(full, bytes, ct);
        Done(change);
        return $"{(exists ? "Überschrieben" : "Angelegt")}: {Show(g, full)} ({Size(bytes.Length)}, {summary})";
    }

    /// <summary>Erzeugte Datei für die Dateikarte im Chat; null, wenn es sie nicht (mehr) gibt.</summary>
    public OutputFile? Output(string path)
    {
        try
        {
            var (g, full) = Resolve(path, false);
            var info = new FileInfo(full);
            return info.Exists ? new OutputFile { Path = Show(g, full), Name = info.Name, Size = info.Length } : null;
        }
        catch { return null; }
    }

    private async Task<string> ReplaceAsync(string path, string oldText, string newText, bool all, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        if (!File.Exists(full)) throw new ToolException($"Datei nicht gefunden: {path}");
        if (oldText.Length == 0) throw new ToolException("old_text ist leer.");
        string? content = ReadText(full, out _);
        if (content == null) throw new ToolException("Keine Textdatei.");
        // Zeilenenden der Datei beibehalten, das Modell schickt meist \n
        bool crlf = content.Contains("\r\n");
        if (crlf) { oldText = oldText.Replace("\r\n", "\n").Replace("\n", "\r\n"); newText = newText.Replace("\r\n", "\n").Replace("\n", "\r\n"); }
        int count = Regex.Matches(content, Regex.Escape(oldText)).Count;
        if (count == 0) throw new ToolException("old_text kommt in der Datei nicht vor (Leerzeichen und Einrückung prüfen, ggf. neu lesen).");
        if (count > 1 && !all) throw new ToolException($"old_text kommt {count}-mal vor – mehr Umgebung angeben oder replace_all setzen.");
        string updated = all ? content.Replace(oldText, newText) : ReplaceFirst(content, oldText, newText);
        var change = new FileChange { Kind = "write", Path = Show(g, full) };
        change.Before = Content(content, change);
        change.After = Content(updated, change);
        await Allow("Datei ändern: " + Show(g, full), change, ct, g);
        Encoding encoding = DetectEncoding(full);
        await File.WriteAllTextAsync(full, updated, encoding, ct);
        Done(change);
        return $"Geändert: {Show(g, full)} ({count} Stelle{(count == 1 ? "" : "n")})";
    }

    private async Task<string> CreateFolderAsync(string path, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        if (Directory.Exists(full)) return $"Gibt es schon: {Show(g, full)}";
        var change = new FileChange { Kind = "folder", Path = Show(g, full) };
        await Allow("Ordner anlegen: " + Show(g, full), change, ct, g);
        Directory.CreateDirectory(full);
        Done(change);
        return $"Angelegt: {Show(g, full)}/";
    }

    private async Task<string> MoveAsync(string from, string to, CancellationToken ct)
    {
        var (gFrom, source) = Resolve(from, true);
        var (gTo, target) = Resolve(to, true);
        bool folder = Directory.Exists(source);
        if (!folder && !File.Exists(source)) throw new ToolException($"Nicht gefunden: {from}");
        if (source.Equals(gFrom.Root, PathComparison)) throw new ToolException("Der freigegebene Ordner selbst lässt sich nicht verschieben.");
        if (File.Exists(target) || Directory.Exists(target)) throw new ToolException($"Ziel gibt es schon: {to}");
        var change = new FileChange { Kind = "move", Path = Show(gFrom, source), Target = Show(gTo, target), Detail = folder ? "Ordner" : null };
        await Allow("Umbenennen/verschieben: " + Show(gFrom, source), change, ct, gFrom, gTo);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (folder) Directory.Move(source, target);
        else File.Move(source, target);
        Done(change);
        return $"Verschoben: {Show(gFrom, source)} → {Show(gTo, target)}";
    }

    private async Task<string> DeleteAsync(string path, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        bool folder = Directory.Exists(full);
        if (!folder && !File.Exists(full)) throw new ToolException($"Nicht gefunden: {path}");
        if (full.Equals(g.Root, PathComparison)) throw new ToolException("Der freigegebene Ordner selbst lässt sich nicht löschen.");
        string detail = folder ? $"Ordner samt Inhalt ({Directory.EnumerateFileSystemEntries(full, "*", SearchOption.AllDirectories).Take(10001).Count()} Einträge)" : Size(new FileInfo(full).Length);
        var change = new FileChange { Kind = "delete", Path = Show(g, full), Detail = detail + " – kommt in den Papierkorb" };
        if (!folder) change.Before = Content(ReadText(full, out _), change);
        await Allow((folder ? "Ordner löschen: " : "Datei löschen: ") + Show(g, full), change, ct);
        await Trash.MoveAsync(full, folder);
        Done(change);
        return $"In den Papierkorb: {Show(g, full)}";
    }

    private async Task<string> RunCommandAsync(string command, string folder, string shell, int timeout, CancellationToken ct)
    {
        if (!commands) throw new ToolException("Befehle sind für diesen Chat nicht eingeschaltet.");
        if (command.Trim().Length == 0) throw new ToolException("Kein Befehl.");
        // Arbeitsordner: mit Freigabe ein Ordner mit Vollzugriff, sonst ein vollständiger Pfad bzw. der Benutzerordner
        string dir, shown;
        GrantedLocation? first = grants.FirstOrDefault(x => x.Write);
        if (first != null)
        {
            var (g, d) = folder.Trim().Length > 0 ? Resolve(folder, true) : (first, first.Root);
            dir = d; shown = Show(g, d);
        }
        else
        {
            dir = folder.Trim().Length > 0 ? folder.Trim() : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Path.IsPathFullyQualified(dir)) throw new ToolException($"Ohne freigegebenen Ordner braucht folder einen vollständigen Pfad: {folder}");
            shown = dir;
        }
        if (!Directory.Exists(dir)) throw new ToolException($"Ordner nicht gefunden: {folder}");
        bool cmd = OperatingSystem.IsWindows() && shell.Trim().Equals("cmd", StringComparison.OrdinalIgnoreCase);
        var change = new FileChange { Kind = "command", Path = shown, After = command, Shell = !OperatingSystem.IsWindows() ? "bash" : cmd ? "cmd" : "powershell" };
        await Allow("Befehl ausführen in " + shown, change, ct);
        Done(change);

        var start = new ProcessStartInfo
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (cmd)
        {
            // cmd: Codepage UTF-8 (65001), damit Umlaute in der Ausgabe stimmen
            // Befehlszeile roh übergeben: /s entfernt nur die äußeren Anführungszeichen, der Rest bleibt wie geschrieben
            start.FileName = "cmd.exe";
            start.Arguments = "/d /s /c \"chcp 65001 >nul & " + command + "\"";
        }
        else if (OperatingSystem.IsWindows())
        {
            start.FileName = "powershell.exe";
            foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                         "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8; " + command })
                start.ArgumentList.Add(a);
        }
        else
        {
            start.FileName = "/bin/bash";
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(command);
        }
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        using Process process = Process.Start(start) ?? throw new ToolException("Befehl ließ sich nicht starten.");
        process.StandardInput.Close();
        var output = new StringBuilder();
        void Add(string? line)
        {
            if (line == null) return;
            lock (output) { if (output.Length < MaxOutputChars * 2) output.AppendLine(line); }
        }
        process.OutputDataReceived += (_, e) => Add(e.Data);
        process.ErrorDataReceived += (_, e) => Add(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(timeout));
        bool timedOut = false;
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            timedOut = true;
        }
        if (!timedOut) process.WaitForExit();   // restliche Ausgabe abholen
        string text;
        lock (output) text = output.ToString().TrimEnd();
        if (text.Length > MaxOutputChars) text = text[..(MaxOutputChars / 2)] + "\n… (gekürzt) …\n" + text[^(MaxOutputChars / 2)..];
        return (timedOut ? $"Abgebrochen nach {timeout} s." : $"Exit-Code {process.ExitCode}.") + (text.Length > 0 ? "\n" + text : " (keine Ausgabe)");
    }

    // ------------------------------------------------------------------ Hilfen

    /// <summary>Textdatei lesen; null = Binärdatei (Nullbytes am Anfang) oder nicht lesbar. size = Dateigröße.</summary>
    public static string? ReadText(string path, out long size)
    {
        size = 0;
        try
        {
            var info = new FileInfo(path);
            size = info.Length;
            if (size > 20_000_000) return null;
            byte[] data = File.ReadAllBytes(path);
            int check = Math.Min(data.Length, 8192);
            for (int i = 0; i < check; i++) if (data[i] == 0) return null;
            using var reader = new StreamReader(new MemoryStream(data), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch { return null; }
    }

    /// <summary>Kodierung einer vorhandenen Datei beibehalten (UTF-8 mit oder ohne BOM, UTF-16).</summary>
    private static Encoding DetectEncoding(string path)
    {
        byte[] head = new byte[3];
        using (FileStream f = File.OpenRead(path)) _ = f.Read(head, 0, 3);
        if (head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) return new UTF8Encoding(true);
        if (head[0] == 0xFF && head[1] == 0xFE) return Encoding.Unicode;
        if (head[0] == 0xFE && head[1] == 0xFF) return Encoding.BigEndianUnicode;
        return new UTF8Encoding(false);
    }

    private static string ReplaceFirst(string text, string oldText, string newText)
    {
        int i = text.IndexOf(oldText, StringComparison.Ordinal);
        return text[..i] + newText + text[(i + oldText.Length)..];
    }


    public static string Size(long bytes) => bytes switch
    {
        < 1024 => bytes + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#") + " KB",
        _ => (bytes / 1024.0 / 1024).ToString("0.#") + " MB",
    };

    private static string Str(JsonObject args, string key) => args[key]?.ToString() ?? "";

    private static int? Int(JsonObject args, string key) => args[key] switch
    {
        JsonValue v when v.TryGetValue(out int i) => i,
        JsonValue v when v.TryGetValue(out double d) => (int)d,
        JsonValue v when int.TryParse(v.ToString(), out int i) => i,
        _ => null,
    };

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };
    private static JsonObject Int(string description) => new() { ["type"] = "integer", ["description"] = description };
    private static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };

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

/// <summary>Löschen in den Papierkorb: Windows über die Shell, Linux mit „gio trash“ (ohne gio wird nicht gelöscht).</summary>
internal static class Trash
{
    public static async Task MoveAsync(string path, bool folder)
    {
        if (OperatingSystem.IsWindows())
        {
            if (folder)
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            else
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return;
        }
        var start = new ProcessStartInfo("gio") { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add("trash");
        start.ArgumentList.Add(path);
        Process? p;
        try { p = Process.Start(start); }
        catch { throw new IOException("„gio“ fehlt – ohne Papierkorb wird nicht gelöscht (Paket libglib2.0-bin)."); }
        if (p == null) throw new IOException("„gio trash“ ließ sich nicht starten.");
        string error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new IOException("Papierkorb: " + error.Trim());
    }
}

internal static class StringExtensions
{
    public static string Truncate(this string s, int max) => s.Length > max ? s[..max] + " …" : s;
}
