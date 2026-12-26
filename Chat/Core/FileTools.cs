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

    /// <summary>
    /// Fragt der Modus bei dieser Art? (Entscheidung des Nutzers 17.12.2026; Web-Inhalte im Verlauf ändern daran nichts)
    /// Arten: create/write/folder/move/copy/zip/unzip (Änderungen), delete, command, commandDelete (Befehl, der löscht),
    /// download (Browser), browser (Klick/Tippen).
    /// </summary>
    public static bool Asks(string? mode, string kind) => Normalize(mode) switch
    {
        Yolo => kind is "commandDelete" or "download",
        AskCommands => kind is "command" or "commandDelete" or "download",
        AskDelete => kind is "delete" or "command" or "commandDelete" or "download" or "browser",
        _ => true,
    };

    // Befehle, die etwas löschen (PowerShell, cmd, bash, git): dann fragt auch YOLO
    private static readonly Regex DeletePattern = new(
        @"(^|[\s;&|(`{])(rm|rmdir|rd|del|erase|unlink|shred|ri|Remove-Item|Clear-Content|Clear-RecycleBin|Format-Volume|format|diskpart|cipher)(\.exe)?(?=$|[\s;&|)])" +
        @"|\bgit\s+(clean|reset\s+--hard|push\s+.*(--force|-f\b|--delete|:))|\[System\.IO\.(File|Directory)\]::Delete|\.Delete\(|\bfind\b.*\s-delete\b|\bRemove-\w+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Löscht der Befehl vermutlich etwas? (Mustersuche, kann Sonderfälle übersehen)</summary>
    public static bool DeletesSomething(string? command) => command != null && DeletePattern.IsMatch(command);
}

/// <summary>
/// Ein für den Chat freigegebener Ort mit vollem Pfad. Trusted: Zentrale bzw. Projektordner – Anlegen, Ändern und Verschieben
/// ohne Rückfrage (Löschen und Befehle folgen weiter dem Modus des Chats). Confirm: Wissensordner eines Bereichs mit „KI schlägt
/// vor“ – jede Änderung dort fragt nach, unabhängig vom Modus (auch YOLO).
/// Hidden: volle Pfade von Dateien, die im Ort nicht aufgelistet werden (Hilfsdateien älterer Chats in „Anhänge“).
/// </summary>
internal sealed record GrantedLocation(Location Location, bool Write, string Root, bool Trusted = false, IReadOnlySet<string>? Hidden = null, bool Confirm = false)
{
    public bool IsHidden(string full) => Hidden?.Contains(Path.GetFullPath(full)) == true;
}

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
    /// <summary>Vom Nutzer rückgängig gemacht (Reiter „Geändert“).</summary>
    public bool Reverted { get; set; }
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
    /// Web-Inhalte sind im Verlauf. Nur gemerkt: ob nachgefragt wird, entscheidet allein der Modus (Entscheidung des Nutzers 17.12.2026).
    /// </summary>
    public void MarkWeb() => web.Read = true;

    /// <summary>Befehle (run_command) live im Reiter „KI“ des Terminals zeigen; null = nirgends.</summary>
    public ICommandMirror? Mirror { get; init; }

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
            Tool("files_list", Lang.T("files.tool.list"),
                 new() { ["path"] = Str(Lang.T("files.arg.folderPath")), ["depth"] = Int(Lang.T("files.arg.depth")) }, "path"),
            Tool("files_read", Lang.T("files.tool.read"),
                 new() { ["path"] = Str(Lang.T("files.arg.filePath")), ["start_line"] = Int(Lang.T("files.arg.startLine")),
                         ["max_lines"] = Int(Lang.T("files.arg.maxLines")) }, "path"),
            Tool("files_search", Lang.T("files.tool.search"),
                 new() { ["path"] = Str(Lang.T("files.arg.searchFolder")), ["name"] = Str(Lang.T("files.arg.namePattern")),
                         ["text"] = Str(Lang.T("files.arg.searchText")) }, "path"),
        };
        if (Vision)
            list.Add(Tool(ViewTool, Lang.T("files.tool.view"),
                new() { ["path"] = Str(Lang.T("files.arg.file")), ["pages"] = Str(Lang.T("files.arg.pages", MaxViewImages)) }, "path"));
        if (grants.Any(g => g.Write))
        {
            list.Add(Tool("files_write", Lang.T("files.tool.write"),
                new() { ["path"] = Str(Lang.T("files.arg.file")), ["content"] = Str(Lang.T("files.arg.content")) }, "path", "content"));
            list.Add(Tool(DocumentTool, Lang.T("files.tool.document"),
                new() { ["path"] = Str(Lang.T("files.arg.documentPath")), ["content"] = Str(Lang.T("files.arg.markdown")) }, "path", "content"));
            list.Add(Tool("files_replace", Lang.T("files.tool.replace"),
                new() { ["path"] = Str(Lang.T("files.arg.file")), ["old_text"] = Str(Lang.T("files.arg.oldText")), ["new_text"] = Str(Lang.T("files.arg.newText")),
                        ["replace_all"] = Bool(Lang.T("files.arg.replaceAll")) }, "path", "old_text", "new_text"));
            list.Add(Tool("files_create_folder", Lang.T("files.tool.createFolder"), new() { ["path"] = Str(Lang.T("files.arg.folder")) }, "path"));
            list.Add(Tool("files_move", Lang.T("files.tool.move"),
                new() { ["from"] = Str(Lang.T("files.arg.from")), ["to"] = Str(Lang.T("files.arg.to")) }, "from", "to"));
            list.Add(Tool("files_copy", Lang.T("files.tool.copy"),
                new() { ["from"] = Str(Lang.T("files.arg.copyFrom")), ["to"] = Str(Lang.T("files.arg.to")) }, "from", "to"));
            list.Add(Tool("files_unzip", Lang.T("files.tool.unzip"),
                new() { ["archive"] = Str(Lang.T("files.arg.archive")), ["to"] = Str(Lang.T("files.arg.unzipTo")) }, "archive", "to"));
            list.Add(Tool("files_zip", Lang.T("files.tool.zip"),
                new()
                {
                    ["paths"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = Lang.T("files.arg.zipPaths") },
                    ["archive"] = Str(Lang.T("files.arg.zipArchive")),
                }, "paths", "archive"));
            list.Add(Tool("files_delete", Lang.T("files.tool.delete"), new() { ["path"] = Str(Lang.T("files.arg.fileOrFolder")) }, "path"));
        }
        if (commands) list.Add(CommandTool());
        return list;
    }

    /// <summary>run_command: unter Windows PowerShell oder cmd (Parameter shell), unter Linux bash.</summary>
    private JsonObject CommandTool()
    {
        string folder = Lang.T(grants.Any(g => g.Write) ? "files.arg.workFolder.granted" : "files.arg.workFolder.path");
        var parameters = new JsonObject
        {
            ["command"] = Str(Lang.T("files.arg.command")), ["folder"] = Str(folder),
            ["timeout_seconds"] = Int(Lang.T("files.arg.timeout")),
        };
        if (OperatingSystem.IsWindows())
        {
            parameters["shell"] = Str(Lang.T("files.arg.shell"));
            return Tool("run_command", Lang.T("files.tool.command.windows"), parameters, "command");
        }
        return Tool("run_command", Lang.T("files.tool.command.linux"), parameters, "command");
    }

    /// <summary>Abschnitt für die Systemanweisung: welche Orte es gibt und was erlaubt ist.</summary>
    public string Prompt()
    {
        if (grants.Count == 0) return CommandPrompt().Trim();
        var text = new StringBuilder(Lang.T("files.prompt.access"));
        // Freigaben mit eigener AGENTS.md (Zentrale und Projekt stehen schon in der Systemanweisung): die KI liest sie selbst,
        // bevor sie dort arbeitet – sichtbar als Karte, Token nur bei Bedarf (Entscheidung des Nutzers 11.12.2026)
        var withEntry = new List<string>();
        foreach (GrantedLocation g in grants)
        {
            text.Append($"\n- {g.Location.Name}: {Lang.T(g.Write ? "files.prompt.write" : "files.prompt.read")} ({g.Root})");
            if (!g.Trusted && !g.Confirm && Central.EntryPath(g.Root) is string entry) withEntry.Add($"{g.Location.Name}/{Path.GetFileName(entry)}");
        }
        text.Append("\n" + Lang.T("files.prompt.readFirst"));
        if (withEntry.Count > 0) text.Append("\n" + Lang.T("files.prompt.rules", string.Join(", ", withEntry)));
        text.Append(CommandPrompt());
        return text.ToString();
    }

    private string CommandPrompt()
    {
        var text = new StringBuilder();
        if (commands) text.Append(" " + Lang.T(OperatingSystem.IsWindows() ? "files.prompt.commands.windows" : "files.prompt.commands.linux"));
        if (commands && !grants.Any(g => g.Write)) text.Append(" " + Lang.T("files.prompt.commands.noFolder"));
        if (mode != PermissionModes.Yolo) text.Append(" " + Lang.T("files.prompt.confirm"));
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
                "files_search" => await Task.Run(() => Search(Str(args, "path"), Str(args, "name"), Str(args, "text"), ct), ct),
                "files_write" => await WriteAsync(Str(args, "path"), args["content"]?.ToString() ?? "", ct),
                "files_replace" => await ReplaceAsync(Str(args, "path"), args["old_text"]?.ToString() ?? "", args["new_text"]?.ToString() ?? "",
                                                      args["replace_all"] is JsonValue v && v.TryGetValue(out bool all) && all, ct),
                DocumentTool => await CreateDocumentAsync(Str(args, "path"), args["content"]?.ToString() ?? "", ct),
                "files_create_folder" => await CreateFolderAsync(Str(args, "path"), ct),
                "files_move" => await MoveAsync(Str(args, "from"), Str(args, "to"), ct),
                "files_delete" => await DeleteAsync(Str(args, "path"), ct),
                "files_copy" => await CopyAsync(Str(args, "from"), Str(args, "to"), ct),
                "files_unzip" => await UnzipAsync(Str(args, "archive"), Str(args, "to"), ct),
                "files_zip" => await ZipAsync(args["paths"] is JsonArray zp ? zp.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList()
                                                                           : new List<string> { Str(args, "paths") }, Str(args, "archive"), ct),
                "run_command" => await RunCommandAsync(Str(args, "command"), Str(args, "folder"), Str(args, "shell"), Math.Clamp(Int(args, "timeout_seconds") ?? 120, 5, 1800), ct),
                _ => Lang.T("tool.unknownShort"),
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (ToolException ex) { return ChatRunner.ToolError(ex.Message); }
        catch (Exception ex) { AppLog.Error(ex); return "Fehler: " + ex.Message; }
    }

    internal sealed class ToolException(string message) : Exception(message);

    /// <summary>
    /// Bestätigung je nach Modus (nach change.Kind: create/folder, write/move, delete, command). In vertrauenswürdigen Orten
    /// (alle beteiligten <paramref name="places"/>) ohne Rückfrage außer beim Löschen.
    /// </summary>
    private async Task Allow(string title, FileChange change, CancellationToken ct, params GrantedLocation[] places)
    {
        // Nur der Modus entscheidet (Web-Inhalte im Verlauf nicht mehr, Entscheidung des Nutzers 17.12.2026)
        if (places.Length > 0 && places.All(g => g.Trusted) && change.Kind is "create" or "write" or "folder" or "move" or "copy" or "zip" or "unzip") return;
        string kind = change.Kind;
        if (kind == "command" && PermissionModes.DeletesSomething(change.After))
        {
            kind = "commandDelete";
            change.Detail = (change.Detail != null ? change.Detail + " · " : "") + Lang.T("files.command.deletes");
        }
        if ((places.Any(g => g.Confirm) || PermissionModes.Asks(mode, kind)) && !await confirm(title, change, ct)) throw new ToolException(Lang.T("files.declined"));
    }

    // ---------------- für Git (GitTools): Ordner auflösen, Rückfrage nach den Git-Rechten

    /// <summary>Freigegebene Orte: Name, voller Pfad, Schreibrecht.</summary>
    internal IEnumerable<(string Name, string Root, bool Write)> Roots => grants.Select(g => (g.Location.Name, g.Root, g.Write));

    /// <summary>Ordner „Ort/relativ“ für Git: voller Pfad, Schreibrecht und Wurzel des Ortes.</summary>
    internal (string Full, bool Write, string Root) GitFolder(string path)
    {
        var (g, full) = Resolve(path, false);
        if (!Directory.Exists(full)) throw new ToolException(Lang.T("folders.notFound", path));
        return (full, g.Write, g.Root);
    }

    /// <summary>Voller Pfad → „Ort/relativ“ (erster Ort, der ihn enthält); null = in keinem.</summary>
    internal string? Shown(string full)
    {
        GrantedLocation? g = grants.FirstOrDefault(x => IsInside(x.Root, full));
        return g == null ? null : Show(g, full);
    }

    /// <summary>Git-Aktion bestätigen lassen, wenn die Stufe „Fragen“ ist. false = abgelehnt.</summary>
    internal async Task<bool> ConfirmGitAsync(string title, FileChange change, bool ask, CancellationToken ct) =>
        !ask || await confirm(title, change, ct);

    /// <summary>Rückfrage für den Browser der KI nach dem Modus (Klick/Tippen: „browser“, Download: „download“).</summary>
    internal async Task<bool> ConfirmBrowserAsync(string title, FileChange change, CancellationToken ct) =>
        !PermissionModes.Asks(mode, change.Kind == "download" ? "download" : "browser") || await confirm(title, change, ct);

    /// <summary>Voller Pfad des Ortes „Ausgabe“ (für Downloads des Browsers); null = keiner.</summary>
    internal string? OutputRoot => grants.FirstOrDefault(g => g.Location.Id == OutputLocationId)?.Root;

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
        change.Detail = (change.Detail != null ? change.Detail + " · " : "") + Lang.T("files.previewTooLarge");
        return null;
    }

    /// <summary>
    /// Pfad des Modells („Ort/Unterordner/Datei“) in einen vollen Pfad innerhalb eines freigegebenen Ortes auflösen.
    /// Abgelehnt: unbekannter Ort, Pfade außerhalb (.., Laufwerke, Verknüpfungen nach draußen), Schreiben ohne Vollzugriff.
    /// </summary>
    private (GrantedLocation Grant, string Full) Resolve(string path, bool write)
    {
        if (grants.Count == 0) throw new ToolException(Lang.T("files.noGrant"));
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
        else throw new ToolException(Lang.T("files.unknownLocation", first, string.Join(", ", grants.Select(x => x.Location.Name))));
        if (OperatingSystem.IsWindows() && rest.Contains(':')) throw new ToolException(Lang.T("files.invalidPath"));
        if (write && !g.Write) throw new ToolException(Lang.T("files.readOnly", g.Location.Name));
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(g.Root, rest)));
        if (!IsInside(g.Root, full)) throw new ToolException(Lang.T("files.outside"));
        CheckLinks(g.Root, full);
        return (g, full);
    }

    /// <summary>
    /// Schreiben der KI in einen Ordner „.git“ ablehnen: Über .git/config und .git/hooks startet Git Programme, das umginge
    /// Rückfragen und verbotene Befehle (Entscheidung des Nutzers 26.12.2026). git selbst (git_*-Werkzeuge, Terminal) und
    /// Aktionen des Nutzers sind nicht betroffen. Auch über Verknüpfungen und den 8.3-Namen (GIT~1).
    /// </summary>
    private static void CheckGitFolder(string full)
    {
        static bool HasGit(string path) => path.Split('/', '\\').Any(p => Regex.IsMatch(p.TrimEnd('.', ' '), @"^(?:\.git|git~\d+)$", RegexOptions.IgnoreCase));
        if (HasGit(full)) throw new ToolException(Lang.T("files.gitProtected"));
        for (string? d = full; d != null; d = Path.GetDirectoryName(d))
        {
            FileSystemInfo info = Directory.Exists(d) ? new DirectoryInfo(d) : new FileInfo(d);
            if (info.Exists && info.LinkTarget != null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target && HasGit(target.FullName))
                throw new ToolException(Lang.T("files.gitProtected"));
        }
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
                throw new ToolException(Lang.T("files.outsideLink"));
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
        if (!Directory.Exists(full)) throw new ToolException(Lang.T("folders.notFound", path));
        var list = new List<Entry>();
        foreach (string d in Directory.GetDirectories(full).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase))
            list.Add(new Entry(System.IO.Path.GetFileName(d), Show(g, d), true, 0, new DirectoryInfo(d).LinkTarget != null));
        foreach (string f in Directory.GetFiles(full).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase))
        {
            if (g.IsHidden(f)) continue;
            var info = new FileInfo(f);
            list.Add(new Entry(info.Name, Show(g, f), false, info.Length, info.LinkTarget != null));
        }
        return list;
    }

    /// <summary>Datei für den Dateibereich: Text (null = Binärdatei oder zu groß), Größe, ob der Chat dort schreiben darf.</summary>
    public (string? Text, long Size, bool Writable) Open(string path)
    {
        var (g, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException(Lang.T("files.notFound", path));
        string? text = ReadText(full, out long size);
        return (text != null && text.Length <= MaxPreviewChars ? text : null, size, g.Write);
    }

    /// <summary>Voller Pfad einer vorhandenen Datei (für Vorschau und „Mit Standardprogramm öffnen“).</summary>
    public string FullPath(string path)
    {
        var (_, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException(Lang.T("files.notFound", path));
        return full;
    }

    /// <summary>Datei aus dem Editor speichern (nur mit Vollzugriff); Zeilenenden und Kodierung der Datei bleiben.</summary>
    public async Task SaveAsync(string path, string content)
    {
        var (_, full) = Resolve(path, true);
        if (!File.Exists(full)) throw new ToolException(Lang.T("files.notFound", path));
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
        if (!folder && !File.Exists(full)) throw new ToolException(Lang.T("files.notFoundAny", path));
        if (full.Equals(g.Root, PathComparison)) throw new ToolException(Lang.T("files.rootChange"));
        return (g, full, folder);
    }

    /// <summary>Umbenennen im selben Ordner; Ergebnis: neuer Pfad („Ort/relativ“).</summary>
    public string UserRename(string path, string newName)
    {
        var (g, full, folder) = UserItem(path);
        newName = newName.Trim();
        if (newName.Length == 0 || newName is "." or ".." || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || newName.Contains('/') || newName.Contains('\\'))
            throw new ToolException(Lang.T("files.invalidName", newName));
        string target = Path.Combine(Path.GetDirectoryName(full)!, newName);
        if (target == full) return Show(g, full);
        // nur Groß-/Kleinschreibung geändert: unter Windows ist das „dieselbe“ Datei
        bool sameItem = target.Equals(full, PathComparison);
        if (!sameItem && (File.Exists(target) || Directory.Exists(target))) throw new ToolException(Lang.T("files.exists", newName));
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

    /// <summary>Voller Pfad eines Ordners (auch der freigegebene Ort selbst), z. B. für „Im Explorer öffnen“.</summary>
    public string FolderFullPath(string path)
    {
        var (_, full) = Resolve(path, false);
        if (!Directory.Exists(full)) throw new ToolException(Lang.T("folders.notFound", path));
        return full;
    }

    private static void CheckName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
            throw new ToolException(Lang.T("files.invalidName", name));
    }

    /// <summary>Neuer Ordner oder neue leere Datei in einem Ordner (auch im Ort selbst); Ergebnis: neuer Pfad.</summary>
    public string UserCreate(string parent, string name, bool folder)
    {
        string dir = FolderFullPath(parent);
        var (g, _) = Resolve(parent, false);
        name = name.Trim();
        CheckName(name);
        string target = Path.Combine(dir, name);
        if (File.Exists(target) || Directory.Exists(target)) throw new ToolException(Lang.T("files.exists", name));
        if (folder) Directory.CreateDirectory(target);
        else File.WriteAllBytes(target, []);
        return Show(g, target);
    }

    /// <summary>
    /// Datei oder Ordner in einen anderen Ordner verschieben bzw. kopieren (Ziehen im Baum, auch zwischen Orten).
    /// Gleicher Name im Ziel: Fehler; Kopie in denselben Ordner: wie „Duplizieren“. Ergebnis: neuer Pfad.
    /// </summary>
    public string UserMove(string path, string targetFolder, bool copy)
    {
        var (_, full, folder) = UserItem(path);
        string dir = FolderFullPath(targetFolder);
        var (tg, _) = Resolve(targetFolder, false);
        if (folder && IsInside(full, dir)) throw new ToolException(Lang.T("files.moveIntoItself"));
        string target = Path.Combine(dir, Path.GetFileName(full));
        if (target.Equals(full, PathComparison)) return copy ? UserDuplicate(path) : Show(tg, full);
        if (File.Exists(target) || Directory.Exists(target)) throw new ToolException(Lang.T("files.exists", Path.GetFileName(full)));
        if (copy) { if (folder) CopyFolder(full, target); else File.Copy(full, target); }
        else if (!folder) File.Move(full, target);
        else if (Path.GetPathRoot(full)!.Equals(Path.GetPathRoot(target), PathComparison)) Directory.Move(full, target);
        else { CopyFolder(full, target); Directory.Delete(full, true); }   // anderes Laufwerk: Directory.Move geht dort nicht
        return Show(tg, target);
    }

    /// <summary>Freier Name im Ordner: „Name“, sonst „Name - Kopie-1.ext“ …</summary>
    private static string FreeName(string dir, string name, bool folder)
    {
        string target = Path.Combine(dir, name);
        string stem = folder ? name : Path.GetFileNameWithoutExtension(name), ext = folder ? "" : Path.GetExtension(name);
        for (int n = 1; File.Exists(target) || Directory.Exists(target); n++) target = Path.Combine(dir, $"{stem} - Kopie-{n}{ext}");
        return target;
    }

    /// <summary>Dateien und Ordner von außerhalb (aus dem Explorer gezogen, volle Pfade) in einen Ordner kopieren.</summary>
    public List<string> UserImport(string targetFolder, IEnumerable<string> sources)
    {
        string dir = FolderFullPath(targetFolder);
        var (g, _) = Resolve(targetFolder, false);
        var result = new List<string>();
        foreach (string s in sources)
        {
            string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(s));
            bool folder = Directory.Exists(source);
            if (!folder && !File.Exists(source)) continue;
            if (folder && IsInside(source, dir)) throw new ToolException(Lang.T("files.moveIntoItself"));
            string target = FreeName(dir, Path.GetFileName(source), folder);
            if (folder) CopyFolder(source, target); else File.Copy(source, target);
            result.Add(Show(g, target));
        }
        return result;
    }

    /// <summary>Datei mit Inhalt (aus der Oberfläche gezogen, Linux: ohne Pfad) in einen Ordner schreiben.</summary>
    public string UserImportData(string targetFolder, string name, byte[] data)
    {
        string dir = FolderFullPath(targetFolder);
        var (g, _) = Resolve(targetFolder, false);
        name = Path.GetFileName(name.Trim());
        CheckName(name);
        string target = FreeName(dir, name, false);
        File.WriteAllBytes(target, data);
        return Show(g, target);
    }

    /// <summary>In den Papierkorb (die Oberfläche hat vorher gefragt).</summary>
    public async Task UserDeleteAsync(string path)
    {
        var (_, full, folder) = UserItem(path);
        await Trash.MoveAsync(full, folder);
    }

    // ---------------- Rückgängig eines Arbeitsschritts der KI (Reiter „Geändert“): Aktion des Nutzers, auch bei „Nur lesen“

    /// <summary>Gibt es die Datei bzw. den Ordner (innerhalb der Orte)?</summary>
    public bool UserExists(string path)
    {
        var (_, full) = Resolve(path, false);
        return File.Exists(full) || Directory.Exists(full);
    }

    /// <summary>
    /// Text in eine Datei schreiben; fehlt sie, wird sie angelegt (createOnly: nur anlegen, nie überschreiben).
    /// Zeilenenden und Kodierung einer vorhandenen Datei bleiben.
    /// </summary>
    public async Task UserRestoreAsync(string path, string content, bool createOnly)
    {
        var (g, full) = Resolve(path, false);
        if (full.Equals(g.Root, PathComparison) || Directory.Exists(full)) throw new ToolException(Lang.T("files.rootChange"));
        bool exists = File.Exists(full);
        if (exists && createOnly) throw new ToolException(Lang.T("files.exists", Path.GetFileName(full)));
        if (!exists)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, new UTF8Encoding(false));
            return;
        }
        string? old = ReadText(full, out _);
        content = content.Replace("\r\n", "\n");
        if (old != null && old.Contains("\r\n")) content = content.Replace("\n", "\r\n");
        await File.WriteAllTextAsync(full, content, DetectEncoding(full));
    }

    /// <summary>Verschieben zurücknehmen: from (heutiger Ort) zurück nach to; to muss frei sein.</summary>
    public void UserMoveBack(string from, string to)
    {
        var (_, source, folder) = UserItem(from);
        var (gTo, target) = Resolve(to, false);
        if (target.Equals(gTo.Root, PathComparison) || File.Exists(target) || Directory.Exists(target))
            throw new ToolException(Lang.T("files.targetExists", to));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (!folder) File.Move(source, target);
        else if (Path.GetPathRoot(source)!.Equals(Path.GetPathRoot(target), PathComparison)) Directory.Move(source, target);
        else { CopyFolder(source, target); Directory.Delete(source, true); }
    }

    /// <summary>Angelegten Ordner wieder entfernen, nur wenn er leer ist.</summary>
    public void UserDeleteEmptyFolder(string path)
    {
        var (_, full, folder) = UserItem(path);
        if (!folder) throw new ToolException(Lang.T("files.notFoundAny", path));
        if (Directory.EnumerateFileSystemEntries(full).Any()) throw new ToolException(Lang.T("change.revert.folderNotEmpty"));
        Directory.Delete(full);
    }

    /// <summary>Pfad für Meldungen: „Ort/relativ“.</summary>
    private static string Show(GrantedLocation g, string full) =>
        (g.Location.Name + "/" + Path.GetRelativePath(g.Root, full).Replace('\\', '/')).TrimEnd('/', '.');

    private string List(string path, int depth)
    {
        var (g, full) = Resolve(path, false);
        if (!Directory.Exists(full)) throw new ToolException(Lang.T("folders.notFound", path));
        var lines = new List<string>();
        void Walk(string folder, int level, string indent)
        {
            IEnumerable<string> dirs, files;
            try
            {
                dirs = Directory.GetDirectories(folder).Order(StringComparer.OrdinalIgnoreCase);
                files = Directory.GetFiles(folder).Order(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) { lines.Add(indent + Lang.T("files.list.unreadable", ex.Message)); return; }
            foreach (string d in dirs)
            {
                if (lines.Count >= MaxListEntries) return;
                // Verknüpfungen (Symlinks, Junctions) nur zeigen, nicht betreten – sie können aus dem Ort hinausführen
                bool link = new DirectoryInfo(d).LinkTarget != null;
                lines.Add($"{indent}📁 {Path.GetFileName(d)}/" + (link ? " " + Lang.T("files.link") : ""));
                if (level < depth && !link && !SkippedFolders.Contains(Path.GetFileName(d))) Walk(d, level + 1, indent + "  ");
            }
            foreach (string f in files)
            {
                if (lines.Count >= MaxListEntries) return;
                if (g.IsHidden(f)) continue;
                var info = new FileInfo(f);
                lines.Add($"{indent}{info.Name}  ({Size(info.Length)}, {info.LastWriteTime:yyyy-MM-dd HH:mm})");
            }
        }
        Walk(full, 1, "");
        if (lines.Count == 0) return $"{Show(g, full)}: leer";
        return Show(g, full) + ":\n" + string.Join("\n", lines) + (lines.Count >= MaxListEntries ? "\n… " + Lang.T("files.list.truncated", MaxListEntries) : "");
    }

    private string Read(string path, int start, int maxLines)
    {
        var (g, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException(Lang.T("files.notFound", path));
        string? text, kind = "";
        long size = new FileInfo(full).Length;
        if (Documents.Supports(full))
        {
            DocContent doc = Documents.Read(full);
            text = doc.Text;
            kind = $", {doc.Summary}" + (doc.Images.Count > 0 ? $", {doc.Images.Count} {(doc.Kind == "PDF" ? Lang.T("files.read.pageImages") : Lang.T("files.read.images"))}" : "")
                 + (doc.PagesWithoutText.Count > 0 ? "; " + Lang.T("files.read.noText", string.Join(", ", doc.PagesWithoutText)) : "")
                 + (doc.Images.Count > 0 ? " – " + Lang.T(Vision ? "files.read.checkView" : "files.read.noVision") : "");
        }
        else if (Documents.IsImageFile(full))
            return Lang.T(Vision ? "files.read.image" : "files.read.image.noVision", Show(g, full), Size(size));
        else if (Documents.IsOldOffice(full))
            return Lang.T("files.read.oldOffice", Show(g, full), Size(size));
        else
        {
            text = ReadText(full, out size);
            if (text == null) return Lang.T("files.read.notText", Show(g, full), Size(size));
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
        if (i < lines.Length) result.Append("… " + Lang.T("files.read.more", i + 1));
        return result.ToString();
    }

    /// <summary>files_view: vorhandene Datei finden (Anzeigename wie in den Werkzeugen, voller Pfad).</summary>
    public (string Shown, string Full) LocateForView(string path)
    {
        var (g, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException(Lang.T("files.notFound", path));
        return (Show(g, full), full);
    }

    /// <summary>files_view: Seiten bzw. Bilder einer Datei für das Modell (die Bilder hängt der ChatRunner an die Anfrage).</summary>
    public (string Text, List<ViewImage> Images) View(string path, string? pages)
    {
        var (g, full) = Resolve(path, false);
        if (!File.Exists(full)) throw new ToolException(Lang.T("files.notFound", path));
        List<string> labels;
        if (Documents.IsImageFile(full)) labels = [Lang.T("doc.imageLabel")];
        else if (Documents.Supports(full)) labels = Documents.Read(full).Images.ToList();
        else throw new ToolException(Lang.T("files.view.unsupported"));
        if (labels.Count == 0) return (Lang.T("files.view.none", Show(g, full)), new());
        List<int> wanted = Documents.ParsePages(pages, labels.Count, MaxViewImages).Take(MaxViewImages).ToList();
        if (wanted.Count == 0) return (Lang.T("files.view.noPage", Show(g, full), labels.Count), new());
        var list = new List<ViewImage>();
        var skipped = new List<string>();
        foreach (int i in wanted)
        {
            byte[]? data = Documents.Image(full, i);
            string label = labels[i].Split(" · ")[0];
            if (data != null && Documents.IsReadableImage(data)) list.Add(new ViewImage { Path = full, Index = i, Label = $"{Show(g, full)}, {label}" });
            else skipped.Add(label);
        }
        string text = Lang.T("files.view.result", Show(g, full), list.Count, string.Join(", ", list.Select(v => v.Label.Split(", ")[^1])), labels.Count)
                      + (skipped.Count > 0 ? " " + Lang.T("files.view.skipped", string.Join(", ", skipped)) : "");
        return (text, list);
    }

    private string Search(string path, string pattern, string text, CancellationToken ct)
    {
        var (g, full) = Resolve(path, false);
        if (!Directory.Exists(full)) throw new ToolException(Lang.T("folders.notFound", path));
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
                    if (g.IsHidden(f)) continue;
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
        if (results.Count == 0) return Lang.T("files.search.none");
        return string.Join("\n", results) + (results.Count >= MaxSearchResults ? "\n… " + Lang.T("files.search.truncated", MaxSearchResults) : "");
    }

    private async Task<string> WriteAsync(string path, string content, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        CheckGitFolder(full);
        if (Directory.Exists(full)) throw new ToolException(Lang.T("files.isFolder"));
        bool exists = File.Exists(full);
        var change = new FileChange { Kind = exists ? "write" : "create", Path = Show(g, full) };
        change.Before = exists ? Content(ReadText(full, out _), change) : null;
        change.After = Content(content, change);
        await Allow(Lang.T(exists ? "files.confirm.overwrite" : "files.confirm.create", Show(g, full)), change, ct, g);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content, new UTF8Encoding(false), ct);
        Done(change);
        return $"{(exists ? "Überschrieben" : "Angelegt")}: {Show(g, full)} ({Size(new FileInfo(full).Length)})";
    }

    private async Task<string> CreateDocumentAsync(string path, string content, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        CheckGitFolder(full);
        if (Directory.Exists(full)) throw new ToolException(Lang.T("files.isFolder"));
        string ext = Path.GetExtension(full).ToLowerInvariant();
        if (!DocumentWriter.Supports(ext)) throw new ToolException(Lang.T("files.document.extension"));
        if (content.Trim().Length == 0) throw new ToolException(Lang.T("files.document.empty"));
        bool exists = File.Exists(full);
        var change = new FileChange { Kind = exists ? "write" : "create", Path = Show(g, full), Detail = Lang.T("files.document.fromMarkdown", DocumentWriter.KindName(ext)) };
        change.After = Content(content, change);
        await Allow(Lang.T(exists ? "files.confirm.overwriteDocument" : "files.confirm.createDocument", Show(g, full)), change, ct, g);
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
        CheckGitFolder(full);
        if (!File.Exists(full)) throw new ToolException(Lang.T("files.notFound", path));
        if (oldText.Length == 0) throw new ToolException(Lang.T("files.replace.empty"));
        string? content = ReadText(full, out _);
        if (content == null) throw new ToolException(Lang.T("files.replace.notText"));
        // Zeilenenden der Datei beibehalten, das Modell schickt meist \n
        bool crlf = content.Contains("\r\n");
        if (crlf) { oldText = oldText.Replace("\r\n", "\n").Replace("\n", "\r\n"); newText = newText.Replace("\r\n", "\n").Replace("\n", "\r\n"); }
        int count = Regex.Matches(content, Regex.Escape(oldText)).Count;
        if (count == 0) throw new ToolException(Lang.T("files.replace.notFound"));
        if (count > 1 && !all) throw new ToolException(Lang.T("files.replace.many", count));
        string updated = all ? content.Replace(oldText, newText) : ReplaceFirst(content, oldText, newText);
        var change = new FileChange { Kind = "write", Path = Show(g, full) };
        change.Before = Content(content, change);
        change.After = Content(updated, change);
        await Allow(Lang.T("files.confirm.change", Show(g, full)), change, ct, g);
        Encoding encoding = DetectEncoding(full);
        await File.WriteAllTextAsync(full, updated, encoding, ct);
        Done(change);
        return Lang.T(count == 1 ? "files.replace.done.one" : "files.replace.done", Show(g, full), count);
    }

    private async Task<string> CreateFolderAsync(string path, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        CheckGitFolder(full);
        if (Directory.Exists(full)) return Lang.T("files.folder.exists", Show(g, full));
        var change = new FileChange { Kind = "folder", Path = Show(g, full) };
        await Allow(Lang.T("files.confirm.folder", Show(g, full)), change, ct, g);
        Directory.CreateDirectory(full);
        Done(change);
        return $"Angelegt: {Show(g, full)}/";
    }

    private async Task<string> MoveAsync(string from, string to, CancellationToken ct)
    {
        var (gFrom, source) = Resolve(from, true);
        var (gTo, target) = Resolve(to, true);
        CheckGitFolder(source);
        CheckGitFolder(target);
        bool folder = Directory.Exists(source);
        if (!folder && !File.Exists(source)) throw new ToolException(Lang.T("files.notFoundAny", from));
        if (source.Equals(gFrom.Root, PathComparison)) throw new ToolException(Lang.T("files.rootMove"));
        if (File.Exists(target) || Directory.Exists(target)) throw new ToolException(Lang.T("files.targetExists", to));
        var change = new FileChange { Kind = "move", Path = Show(gFrom, source), Target = Show(gTo, target), Detail = folder ? Lang.T("files.arg.folder") : null };
        await Allow("Umbenennen/verschieben: " + Show(gFrom, source), change, ct, gFrom, gTo);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (folder) Directory.Move(source, target);
        else File.Move(source, target);
        Done(change);
        return $"Verschoben: {Show(gFrom, source)} → {Show(gTo, target)}";
    }

    /// <summary>Kopieren: Quelle darf nur lesbar sein (z. B. „Anhänge“), Ziel braucht Vollzugriff; Ordner samt Inhalt.</summary>
    private async Task<string> CopyAsync(string from, string to, CancellationToken ct)
    {
        var (gFrom, source) = Resolve(from, false);
        var (gTo, target) = Resolve(to, true);
        bool folder = Directory.Exists(source);
        if (!folder && !File.Exists(source)) throw new ToolException(Lang.T("files.notFoundAny", from));
        // Ziel ist ein vorhandener Ordner: hinein kopieren (wie im Explorer)
        if (Directory.Exists(target) && !(folder && target.Equals(source, PathComparison))) target = Path.Combine(target, Path.GetFileName(source));
        CheckGitFolder(target);
        if (File.Exists(target) || Directory.Exists(target)) throw new ToolException(Lang.T("files.targetExists", Show(gTo, target)));
        if (folder && IsInside(source, target)) throw new ToolException(Lang.T("files.moveIntoItself"));
        var change = new FileChange { Kind = "copy", Path = Show(gFrom, source), Target = Show(gTo, target), Detail = folder ? Lang.T("files.arg.folder") : Size(new FileInfo(source).Length) };
        await Allow(Lang.T("files.confirm.copy", Show(gFrom, source)), change, ct, gTo);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await Task.Run(() => { if (folder) CopyFolder(source, target); else File.Copy(source, target); }, ct);
        Done(change);
        return Lang.T("files.copied", Show(gFrom, source), Show(gTo, target));
    }

    /// <summary>Höchstens so viel entpackt (Schutz vor ZIP-Bomben).</summary>
    private const long MaxUnzipBytes = 20L * 1024 * 1024 * 1024;
    private const int MaxUnzipEntries = 200_000;

    /// <summary>ZIP in einen Ordner mit Vollzugriff entpacken; Einträge mit Pfaden nach draußen werden abgelehnt, nichts wird überschrieben.</summary>
    private async Task<string> UnzipAsync(string archive, string to, CancellationToken ct)
    {
        var (gZip, zip) = Resolve(archive, false);
        var (gTo, target) = Resolve(to, true);
        if (!File.Exists(zip)) throw new ToolException(Lang.T("files.notFound", archive));
        using System.IO.Compression.ZipArchive z = System.IO.Compression.ZipFile.OpenRead(zip);
        long total = z.Entries.Sum(e => e.Length);
        if (z.Entries.Count > MaxUnzipEntries || total > MaxUnzipBytes) throw new ToolException(Lang.T("files.unzip.tooLarge", z.Entries.Count, Size(total)));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var existing = new List<string>();
        foreach (var e in z.Entries)
        {
            string dest = Path.GetFullPath(Path.Combine(root, e.FullName));
            if (!IsInside(root, Path.TrimEndingDirectorySeparator(dest))) throw new ToolException(Lang.T("files.unzip.outside", e.FullName));
            CheckGitFolder(Path.TrimEndingDirectorySeparator(dest));
            if (e.Name.Length > 0 && File.Exists(dest)) existing.Add(e.FullName);
        }
        if (existing.Count > 0) throw new ToolException(Lang.T("files.unzip.exists", string.Join(", ", existing.Take(5)) + (existing.Count > 5 ? " …" : "")));
        var change = new FileChange
        {
            Kind = "unzip", Path = Show(gZip, zip), Target = Show(gTo, target),
            Detail = Lang.T("files.unzip.detail", z.Entries.Count(e => e.Name.Length > 0), Size(total)),
            After = string.Join("\n", z.Entries.Take(200).Select(e => e.FullName)) + (z.Entries.Count > 200 ? "\n…" : ""),
        };
        await Allow(Lang.T("files.confirm.unzip", Show(gZip, zip)), change, ct, gTo);
        await Task.Run(() =>
        {
            foreach (var e in z.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string dest = Path.GetFullPath(Path.Combine(root, e.FullName));
                if (e.Name.Length == 0) { Directory.CreateDirectory(dest); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                System.IO.Compression.ZipFileExtensions.ExtractToFile(e, dest, false);
            }
        }, ct);
        Done(change);
        return Lang.T("files.unzipped", Show(gZip, zip), Show(gTo, target), z.Entries.Count(e => e.Name.Length > 0));
    }

    /// <summary>Dateien/Ordner in eine neue ZIP-Datei packen (Ziel mit Vollzugriff, endet auf .zip, darf nicht existieren).</summary>
    private async Task<string> ZipAsync(List<string> paths, string archive, CancellationToken ct)
    {
        if (paths.Count == 0) throw new ToolException(Lang.T("files.zip.nothing"));
        if (!archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) archive += ".zip";
        var (gZip, zip) = Resolve(archive, true);
        CheckGitFolder(zip);
        if (File.Exists(zip) || Directory.Exists(zip)) throw new ToolException(Lang.T("files.targetExists", archive));
        var sources = new List<(string Full, bool Folder)>();
        foreach (string p in paths)
        {
            var (_, full) = Resolve(p, false);
            bool folder = Directory.Exists(full);
            if (!folder && !File.Exists(full)) throw new ToolException(Lang.T("files.notFoundAny", p));
            if (folder && IsInside(full, zip)) throw new ToolException(Lang.T("files.zip.inside"));
            sources.Add((full, folder));
        }
        var change = new FileChange
        {
            Kind = "zip", Path = string.Join(", ", sources.Select(s => Shown(s.Full) ?? s.Full)), Target = Show(gZip, zip),
        };
        await Allow(Lang.T("files.confirm.zip", Show(gZip, zip)), change, ct, gZip);
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        int count = 0;
        await Task.Run(() =>
        {
            using var z = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create);
            void Add(string file, string name)
            {
                ct.ThrowIfCancellationRequested();
                if (new FileInfo(file).LinkTarget != null || Path.GetFullPath(file).Equals(zip, PathComparison)) return;
                System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(z, file, name.Replace('\\', '/'), System.IO.Compression.CompressionLevel.Optimal);
                count++;
            }
            void AddFolder(string dir, string prefix)
            {
                if (new DirectoryInfo(dir).LinkTarget != null) return;
                z.CreateEntry(prefix.TrimEnd('/') + "/");
                foreach (string f in Directory.GetFiles(dir)) Add(f, prefix + Path.GetFileName(f));
                foreach (string d in Directory.GetDirectories(dir)) AddFolder(d, prefix + Path.GetFileName(d) + "/");
            }
            foreach (var (full, folder) in sources)
                if (folder) AddFolder(full, Path.GetFileName(full) + "/"); else Add(full, Path.GetFileName(full));
        }, ct);
        change.Detail = Lang.T("files.zip.detail", count, Size(new FileInfo(zip).Length));
        Done(change);
        return Lang.T("files.zipped", Show(gZip, zip), count);
    }

    private async Task<string> DeleteAsync(string path, CancellationToken ct)
    {
        var (g, full) = Resolve(path, true);
        CheckGitFolder(full);
        bool folder = Directory.Exists(full);
        if (!folder && !File.Exists(full)) throw new ToolException(Lang.T("files.notFoundAny", path));
        if (full.Equals(g.Root, PathComparison)) throw new ToolException(Lang.T("files.rootDelete"));
        string detail = folder ? Lang.T("files.delete.folderDetail", Directory.EnumerateFileSystemEntries(full, "*", SearchOption.AllDirectories).Take(10001).Count()) : Size(new FileInfo(full).Length);
        var change = new FileChange { Kind = "delete", Path = Show(g, full), Detail = detail + " – " + Lang.T("files.delete.toBin") };
        if (!folder) change.Before = Content(ReadText(full, out _), change);
        await Allow(Lang.T(folder ? "files.confirm.deleteFolder" : "files.confirm.deleteFile", Show(g, full)), change, ct, g);
        await Trash.MoveAsync(full, folder);
        Done(change);
        return Lang.T("files.deleted", Show(g, full));
    }

    private async Task<string> RunCommandAsync(string command, string folder, string shell, int timeout, CancellationToken ct)
    {
        if (!commands) throw new ToolException(Lang.T("files.command.off"));
        if (command.Trim().Length == 0) throw new ToolException(Lang.T("files.command.empty"));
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
            if (!Path.IsPathFullyQualified(dir)) throw new ToolException(Lang.T("files.command.needPath", folder));
            shown = dir;
        }
        if (!Directory.Exists(dir)) throw new ToolException(Lang.T("folders.notFound", folder));
        bool cmd = OperatingSystem.IsWindows() && shell.Trim().Equals("cmd", StringComparison.OrdinalIgnoreCase);
        // Verbotene Befehle (Einstellungen → Sicherheit): gilt in jedem Modus, auch YOLO
        if (CommandGuard.Check(command) is CommandGuard.Hit hit) throw new ToolException(Lang.T("guard.blocked", CommandGuard.Describe(hit)));
        var change = new FileChange { Kind = "command", Path = shown, After = command, Shell = !OperatingSystem.IsWindows() ? "bash" : cmd ? "cmd" : "powershell" };
        await Allow(Lang.T("files.confirm.command", shown), change, ct);
        Done(change);
        string? run = Mirror?.Start(command, change.Shell, dir);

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
        using Process process = Process.Start(start) ?? throw new ToolException(Lang.T("files.command.startFailed"));
        using CancellationTokenRegistration cancelled = run != null ? ct.Register(() => Mirror!.End(run, Lang.T("terminal.ai.cancelled"))) : default;
        process.StandardInput.Close();
        var output = new StringBuilder();
        void Add(string? line)
        {
            if (line == null) return;
            lock (output) { if (output.Length < MaxOutputChars * 2) output.AppendLine(line); }
            if (run != null) Mirror!.Output(run, line);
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
        if (run != null) Mirror!.End(run, timedOut ? Lang.T("files.command.timeout", timeout) : Lang.T("files.command.exit", process.ExitCode));
        string text;
        lock (output) text = output.ToString().TrimEnd();
        if (text.Length > MaxOutputChars) text = text[..(MaxOutputChars / 2)] + "\n… " + Lang.T("common.truncated") + " …\n" + text[^(MaxOutputChars / 2)..];
        return (timedOut ? Lang.T("files.command.timeout", timeout) : Lang.T("files.command.exit", process.ExitCode)) + (text.Length > 0 ? "\n" + text : " " + Lang.T("files.command.noOutput"));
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
        catch { throw new IOException(Lang.T("files.gioMissing")); }
        if (p == null) throw new IOException(Lang.T("files.gioFailed"));
        string error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new IOException(Lang.T("files.trashError", error.Trim()));
    }
}

internal static class StringExtensions
{
    public static string Truncate(this string s, int max) => s.Length > max ? s[..max] + " …" : s;
}
