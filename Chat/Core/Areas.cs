using System.Text;
using System.Text.Json;

namespace Local_AI_Chat;

/// <summary>
/// Bereich (Entscheidungen des Nutzers 18.12.2026): Name, Symbol, Ordner für das Wissen (Einstieg AGENTS.md, Skills unter
/// .agents/skills), welche Modelle erlaubt sind und wie die KI ihr Gedächtnis pflegt. Beliebig viele, am Anfang keiner. Chats und
/// Projekte speichern die <see cref="Id"/> in ihrem Feld „Hub“; ohne Bereich (oder unbekannte ID) sind sie „Frei“.
/// </summary>
internal sealed class Area
{
    /// <summary>Aus dem Namen gebildet (klein, a–z, 0–9, -), bleibt beim Umbenennen; zugleich Name des Ortes in den Datei-Werkzeugen.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "🏠";
    /// <summary>Ordner für das Wissen; leer = hub\&lt;Id&gt; im Datenordner.</summary>
    public string Path { get; set; } = "";
    /// <summary>false = nur lokale KI; true = auch externe Anbieter (z. B. OpenAI).</summary>
    public bool External { get; set; }
    /// <summary>false = KI schlägt vor, Nutzer bestätigt (Rückfrage beim Schreiben ins Wissen); true = KI schreibt selbst.</summary>
    public bool MemoryAuto { get; set; }
}

/// <summary>Liste der Bereiche in areas.json im Einstellungsordner (im Speicher gehalten, die Datei ändert nur das Programm).</summary>
internal static class Areas
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly object Gate = new();
    private static List<Area>? cache;

    private static string FilePath => System.IO.Path.Combine(Settings.Folder, "areas.json");

    /// <summary>Alle Bereiche in der gespeicherten Reihenfolge (so stehen sie auch in der Seitenleiste).</summary>
    public static List<Area> List()
    {
        lock (Gate)
        {
            if (cache == null)
            {
                cache = new();
                try
                {
                    if (File.Exists(FilePath) && JsonSerializer.Deserialize<List<Area>>(File.ReadAllText(FilePath), Options) is List<Area> list)
                        cache = list.Where(a => a.Id.Length > 0).GroupBy(a => a.Id).Select(g => g.First()).ToList();
                }
                catch (Exception ex) { AppLog.Error(ex); }
            }
            return cache.ToList();
        }
    }

    public static Area? Find(string? id) => string.IsNullOrEmpty(id) ? null : List().FirstOrDefault(a => a.Id == id);

    private static void Write(List<Area> list)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(list, Options));
            File.Move(FilePath + ".tmp", FilePath, true);
            cache = list.ToList();
        }
    }

    /// <summary>
    /// Neu (leere Id: wird aus dem Namen gebildet, Bereich kommt ans Ende) oder ändern (Platz bleibt). taken: weitere vergebene
    /// Namen (freigegebene Ordner), die als ID nicht in Frage kommen.
    /// </summary>
    public static Area Save(Area a, IEnumerable<string>? taken = null)
    {
        List<Area> list = List();
        if (a.Id.Length == 0) a.Id = NewId(a.Name, list, taken ?? []);
        int i = list.FindIndex(x => x.Id == a.Id);
        if (i >= 0) list[i] = a; else list.Add(a);
        Write(list);
        return a;
    }

    /// <summary>Bereich aus der Liste nehmen; der Ordner bleibt.</summary>
    public static void Delete(string id)
    {
        List<Area> list = List();
        if (list.RemoveAll(x => x.Id == id) > 0) Write(list);
    }

    /// <summary>ID aus dem Namen: klein, nur a–z, 0–9 und -; nie eine der festen Bezeichnungen, bei Gleichheit mit Zusatz „-2“ usw.</summary>
    private static string NewId(string name, List<Area> list, IEnumerable<string> extra)
    {
        var id = new StringBuilder();
        foreach (char c in name.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') id.Append(c);
            else if (char.IsWhiteSpace(c) || c is '-' or '_') id.Append('-');
        }
        string baseId = id.ToString().Trim('-');
        while (baseId.Contains("--")) baseId = baseId.Replace("--", "-");
        if (baseId.Length == 0) baseId = "area";
        var taken = new HashSet<string>(list.Select(a => a.Id).Concat(extra).Concat(ChatRunner.ReservedNames), StringComparer.OrdinalIgnoreCase)
            { Central.Anonymous, Skills.Shared, Central.ProjectName, ChatRunner.OutputName, Lang.T("location.attachments"), Lang.T("location.images"), "central" };
        string result = baseId;
        for (int n = 2; taken.Contains(result); n++) result = $"{baseId}-{n}";
        return result;
    }
}
