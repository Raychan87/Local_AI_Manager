using System.Text.Json;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

internal sealed class MemoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..6];
    public string Text { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime Updated { get; set; } = DateTime.Now;
}

/// <summary>
/// KI-Gedächtnis: kurze Einträge, die die KI selbst anlegt („merken“) und die jedem Chat mitgegeben werden. Global in
/// &lt;Datenordner&gt;/memory.json, je Projekt in projects/&lt;id&gt;/memory.json. Welches gilt, legt das Projekt fest
/// (<see cref="Project.MemoryScope"/>); Chats ohne Projekt nutzen das globale.
/// </summary>
internal static class Memory
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Höchstens so viele Einträge je Gedächtnis (älteste fallen nicht von selbst weg – die KI wird gebeten aufzuräumen).</summary>
    public const int MaxEntries = 200;

    /// <summary>Datei eines Gedächtnisses; projectId null = global.</summary>
    private static string FilePath(string? projectId) =>
        projectId == null ? Path.Combine(Settings.DataFolder, "memory.json") : Path.Combine(Projects.Folder(projectId), "memory.json");

    public static List<MemoryEntry> Load(string? projectId)
    {
        try
        {
            string f = FilePath(projectId);
            if (File.Exists(f)) return JsonSerializer.Deserialize<List<MemoryEntry>>(File.ReadAllText(f), Options) ?? new();
        }
        catch { }
        return new();
    }

    public static void Save(string? projectId, List<MemoryEntry> entries)
    {
        string f = FilePath(projectId);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(entries, Options));
        File.Move(f + ".tmp", f, true);
    }

    /// <summary>Welche Gedächtnisse ein Chat liest und in welches er schreibt (null = global).</summary>
    public static (List<string?> Read, string? Write) Scope(Project? project) => project?.MemoryScope switch
    {
        null or "global" => (new List<string?> { null }, null),
        "project" => (new List<string?> { project.Id }, project.Id),
        _ => (new List<string?> { null, project.Id }, project.Id),
    };

    // ------------------------------------------------------------------ Werkzeuge für das Modell

    public static JsonArray Definitions() => new()
    {
        Tool("memory_save", "Merkt sich etwas dauerhaft für künftige Chats (Vorlieben, Fakten über den Nutzer oder seine Projekte, " +
             "Absprachen). Nur Dauerhaftes und Nützliches, kurz und eigenständig formuliert; nichts Vertrauliches wie Passwörter.",
             new JsonObject { ["text"] = Prop("Der Eintrag, ein bis zwei Sätze") }, "text"),
        Tool("memory_update", "Ändert einen Eintrag im Gedächtnis (z. B. wenn sich etwas geändert hat).",
             new JsonObject { ["id"] = Prop("ID des Eintrags"), ["text"] = Prop("Neuer Text") }, "id", "text"),
        Tool("memory_delete", "Löscht einen Eintrag aus dem Gedächtnis (veraltet, falsch oder auf Wunsch des Nutzers).",
             new JsonObject { ["id"] = Prop("ID des Eintrags") }, "id"),
    };

    public static bool Handles(string name) => name is "memory_save" or "memory_update" or "memory_delete";

    /// <summary>Werkzeug ausführen. readIds: Gedächtnisse, deren Einträge geändert/gelöscht werden dürfen; write: neues kommt hierhin.</summary>
    public static string Run(string name, JsonObject args, List<string?> readIds, string? write)
    {
        string text = (args["text"]?.ToString() ?? "").Trim();
        string id = (args["id"]?.ToString() ?? "").Trim().Trim('[', ']');
        if (name == "memory_save")
        {
            if (text.Length == 0) return "Fehler: kein Text.";
            List<MemoryEntry> list = Load(write);
            if (list.Count >= MaxEntries) return $"Fehler: Das Gedächtnis ist voll ({MaxEntries} Einträge). Erst Veraltetes löschen oder zusammenfassen.";
            var e = new MemoryEntry { Text = text };
            list.Add(e);
            Save(write, list);
            return $"Gemerkt [{e.Id}]: {text}";
        }
        foreach (string? scope in readIds)
        {
            List<MemoryEntry> list = Load(scope);
            MemoryEntry? e = list.FirstOrDefault(x => x.Id == id);
            if (e == null) continue;
            if (name == "memory_delete")
            {
                list.Remove(e);
                Save(scope, list);
                return $"Vergessen [{id}]: {e.Text}";
            }
            if (text.Length == 0) return "Fehler: kein Text.";
            e.Text = text;
            e.Updated = DateTime.Now;
            Save(scope, list);
            return $"Geändert [{id}]: {text}";
        }
        return $"Fehler: Kein Eintrag mit der ID „{id}“.";
    }

    /// <summary>Abschnitt für die Systemanweisung: alle Einträge mit ID.</summary>
    public static string Prompt(List<string?> readIds)
    {
        var lines = new List<string>();
        foreach (string? scope in readIds)
            foreach (MemoryEntry e in Load(scope))
                lines.Add($"- [{e.Id}] {e.Text}" + (readIds.Count > 1 ? (scope == null ? " (global)" : " (Projekt)") : ""));
        return lines.Count == 0 ? "(noch leer)" : string.Join("\n", lines);
    }

    private static JsonObject Prop(string description) => new() { ["type"] = "string", ["description"] = description };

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

/// <summary>
/// Gedächtnis-Pflege im Hintergrund: liest die neuen Nachrichten eines Chats und das bisherige Gedächtnis und lässt ein
/// Modell entscheiden, was neu dazukommt, was korrigiert und was gelöscht wird (vorsichtig: im Zweifel nichts).
/// </summary>
internal static class MemoryCurator
{
    private const int MaxChanges = 10;
    private const int ToolChars = 300;

    public sealed record Result(int Added, int Updated, int Deleted)
    {
        public bool Any => Added + Updated + Deleted > 0;
    }

    private const string Instructions =
        "Du pflegst das Langzeitgedächtnis eines KI-Assistenten. Du bekommst die bisherigen Einträge (mit ID) und einen neuen " +
        "Gesprächsausschnitt. Entscheide, was der Assistent sich für KÜNFTIGE Gespräche merken sollte:\n" +
        "- Merken: dauerhafte Vorlieben, Arbeitsweisen und Absprachen des Nutzers, Fakten über ihn, seine Projekte, Geräte und " +
        "Programme, wiederkehrende Ziele, ausdrückliche Bitten wie „merk dir …“.\n" +
        "- Nicht merken: Einmaliges und Belangloses, Inhalte der Aufgabe selbst, allgemeines Wissen, Vermutungen, Vertrauliches " +
        "(Passwörter, Keys, Gesundheits- oder Finanzdaten), alles, was schon so in den Einträgen steht.\n" +
        "- Korrigieren (update), wenn sich etwas geändert hat oder zwei Einträge zusammengehören (dann einen ändern, den anderen löschen).\n" +
        "- Löschen (delete), wenn ein Eintrag nachweislich falsch oder überholt ist oder der Nutzer es wünscht.\n" +
        "Einträge kurz, eigenständig verständlich, in der Sprache des Nutzers, ein bis zwei Sätze. Im Zweifel nichts tun – " +
        "ein falscher Eintrag ist schlimmer als ein fehlender.\n" +
        "Antworte NUR mit JSON in dieser Form, ohne weiteren Text:\n" +
        "{\"add\": [\"neuer Eintrag\"], \"update\": [{\"id\": \"abc123\", \"text\": \"neuer Text\"}], \"delete\": [\"abc123\"]}\n" +
        "Gibt es nichts zu tun: {\"add\": [], \"update\": [], \"delete\": []}";

    /// <summary>Nachrichten chat.Messages[from..to) auswerten und das Gedächtnis ändern. null = nichts Neues vom Nutzer.</summary>
    public static async Task<Result?> RunAsync(LlmClient llm, Conversation chat, int from, int to, ModelInfo model, CancellationToken ct)
    {
        List<Message> fresh = chat.Messages.Skip(from).Take(to - from).ToList();
        if (!fresh.Any(n => n.Role == "user")) return null;
        var (read, write) = Memory.Scope(Projects.Load(chat.ProjectId));
        string entries = Memory.Prompt(read);

        // Ausschnitt von hinten auffüllen, bis der Kontext des Modells (grob) voll ist
        int budget = Math.Clamp((model.Context ?? 16384) * 3 - 8000 - entries.Length, 4000, 60000);
        var lines = new List<string>();
        int used = 0;
        for (int i = fresh.Count - 1; i >= 0 && used < budget; i--)
        {
            Message n = fresh[i];
            string line = n.Role switch
            {
                "user" => "Nutzer: " + n.Text,
                "assistant" when n.Text.Trim().Length > 0 => "Assistent: " + n.Text,
                "tool" => $"(Werkzeug {n.ToolName}: {n.Text.Truncate(ToolChars)})",
                _ => "",
            };
            if (line.Length == 0) continue;
            if (used + line.Length > budget) line = line[..Math.Max(0, budget - used)] + " …";
            lines.Insert(0, line);
            used += line.Length;
        }

        var request = new JsonObject
        {
            ["model"] = model.Id,
            ["temperature"] = 0.2,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = Instructions },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = $"# Bisherige Einträge\n{entries}\n\n# Neuer Gesprächsausschnitt\n{string.Join("\n\n", lines)}\n\n" +
                                  "Antworte jetzt nur mit dem JSON.",
                },
            },
        };
        ResponseResult r = await llm.StreamAsync(request, _ => { }, _ => { }, ct);
        JsonObject? changes = ParseJson(r.Text.ToString());
        if (changes == null) throw new Exception("Das Modell hat kein gültiges JSON geliefert.");
        return Apply(changes, read, write);
    }

    /// <summary>Erstes JSON-Objekt aus der Antwort (ohne &lt;think&gt;-Teil und Codeblock-Zeichen).</summary>
    private static JsonObject? ParseJson(string text)
    {
        int think = text.LastIndexOf("</think>", StringComparison.Ordinal);
        if (think >= 0) text = text[(think + 8)..];
        int start = text.IndexOf('{'), end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try { return JsonNode.Parse(text[start..(end + 1)]) as JsonObject; }
        catch { return null; }
    }

    private static Result Apply(JsonObject changes, List<string?> read, string? write)
    {
        int added = 0, updated = 0, deleted = 0;
        // Ändern und Löschen in dem Gedächtnis, in dem der Eintrag steht
        var updates = (changes["update"] as JsonArray ?? new JsonArray()).Take(MaxChanges)
            .Select(u => (Id: u?["id"]?.ToString().Trim('[', ']', ' ') ?? "", Text: (u?["text"]?.ToString() ?? "").Trim())).ToList();
        var deletes = (changes["delete"] as JsonArray ?? new JsonArray()).Take(MaxChanges)
            .Select(d => (d is JsonObject o ? o["id"]?.ToString() : d?.ToString())?.Trim('[', ']', ' ') ?? "").ToHashSet();
        foreach (string? scope in read)
        {
            List<MemoryEntry> list = Memory.Load(scope);
            bool changed = false;
            foreach (var (id, text) in updates)
                if (text.Length > 0 && list.FirstOrDefault(e => e.Id == id) is MemoryEntry e && e.Text != text)
                {
                    e.Text = text;
                    e.Updated = DateTime.Now;
                    updated++;
                    changed = true;
                }
            deleted += list.RemoveAll(e => deletes.Contains(e.Id));
            changed |= list.Count != Memory.Load(scope).Count;
            if (changed) Memory.Save(scope, list);
        }
        // Neues dahin, wo der Chat sich etwas merkt
        List<MemoryEntry> target = Memory.Load(write);
        int before = target.Count;
        foreach (JsonNode? a in (changes["add"] as JsonArray ?? new JsonArray()).Take(MaxChanges))
        {
            string text = (a is JsonObject o ? o["text"]?.ToString() : a?.ToString())?.Trim() ?? "";
            if (text.Length == 0 || target.Count >= Memory.MaxEntries
                || target.Any(e => e.Text.Equals(text, StringComparison.OrdinalIgnoreCase))) continue;
            target.Add(new MemoryEntry { Text = text });
            added++;
        }
        if (target.Count != before) Memory.Save(write, target);
        return new Result(added, updated, deleted);
    }
}
