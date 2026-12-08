using System.Text.Json;

namespace Local_AI_Manager;

internal sealed record McpState(string State, string Recipe, string? Area, string[] Models, string[] Loras,
                                string? Style, string? Character, string? Size, string? Seed,
                                DateTime Start, DateTime? End, string? Error)
{
    /// <summary>"running" ohne Rückmeldung länger als das höchste Zeitlimit von comfy-mcp: vermutlich abgebrochen.</summary>
    public bool Hung => State == "running" && DateTime.Now - Start > TimeSpan.FromSeconds(2500);
    public bool Running => State == "running" && !Hung;
}

/// <summary>Liest ComfyUI-MCP\status.json (schreibt comfy-mcp bei jedem Bild-Rezept).</summary>
internal static class McpStatus
{
    private static readonly DateTime programStart = DateTime.Now;
    private static DateTime readAt = DateTime.MinValue;
    private static McpState? last;

    /// <summary>Stand aus status.json; Bilder, die vor dem Start des Trays fertig wurden, werden nicht angezeigt.</summary>
    public static McpState? Read()
    {
        McpState? s = ReadRaw();
        if (s == null || s.Running) return s;
        return (s.End ?? s.Start) < programStart ? null : s;
    }

    private static McpState? ReadRaw()
    {
        try
        {
            var info = new FileInfo(Paths.McpStatus);
            if (!info.Exists) return null;
            if (info.LastWriteTimeUtc == readAt) return last;

            string text;
            using (var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs))
                text = sr.ReadToEnd();

            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement e = doc.RootElement;
            last = new McpState(
                Json.Text(e, "state") ?? "?",
                Json.Text(e, "recipe") ?? "?",
                Json.Text(e, "area"),
                Json.Items(e, "models"),
                Json.Items(e, "loras"),
                Json.Text(e, "style"),
                Json.Text(e, "character"),
                Json.Text(e, "size"),
                Json.Text(e, "seed"),
                ToTime(Json.Number(e, "start")) ?? DateTime.Now,
                ToTime(Json.Number(e, "end")),
                Json.Text(e, "error"));
            readAt = info.LastWriteTimeUtc;
            return last;
        }
        catch
        {
            return last;   // Datei wird gerade geschrieben: alten Stand behalten
        }
    }

    private static DateTime? ToTime(double? unix) =>
        unix is double u ? DateTimeOffset.FromUnixTimeMilliseconds((long)(u * 1000)).LocalDateTime : null;
}
