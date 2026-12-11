using System.Text.Json.Nodes;

namespace Local_AI_Chat;

// Gemeinsame Datei aller Local-AI-Programme: Manager, Chat und Translate haben je eine Kopie dieser Klasse
// (Manager schreibt, Chat und Translate lesen). Änderungen am Dateiformat bitte in allen drei Dateien machen.

/// <summary>
/// Ports von llama-swap und Bild-MCP auf diesem PC, eingestellt im Manager: Windows %APPDATA%\Local_AI\Config\ports.json,
/// Linux ~/.config/Local_AI/Config/ports.json. Gelten, solange als Server dieser PC (127.0.0.1, localhost) eingestellt ist.
/// Wird neu gelesen, sobald sich die Datei ändert.
/// </summary>
internal static class LocalPorts
{
    public const int DefaultSwap = 9292, DefaultMcp = 9294, DefaultSearch = 9296;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", "Config", "ports.json");

    private static readonly object gate = new();
    private static (DateTime Stamp, int Swap, int Mcp, int Search) cache = (DateTime.MinValue, DefaultSwap, DefaultMcp, DefaultSearch);

    public static int Swap => Current().Swap;
    public static int Mcp => Current().Mcp;
    /// <summary>Port von SearXNG (Suchdienst des Managers).</summary>
    public static int Search => Current().Search;

    /// <summary>Ist der Server dieser PC? Dann gelten die Ports des Managers.</summary>
    public static bool IsLocal(string? server) =>
        (server ?? "").Trim().ToLowerInvariant() is "" or "127.0.0.1" or "localhost" or "::1" or "[::1]";

    private static (DateTime Stamp, int Swap, int Mcp, int Search) Current()
    {
        lock (gate)
        {
            DateTime stamp;
            try { stamp = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue; }
            catch { return cache; }
            if (stamp == cache.Stamp) return cache;
            int swap = DefaultSwap, mcp = DefaultMcp, search = DefaultSearch;
            try
            {
                if (stamp != DateTime.MinValue && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject o)
                {
                    swap = Valid(o["swapPort"]) ?? DefaultSwap;
                    mcp = Valid(o["mcpPort"]) ?? DefaultMcp;
                    search = Valid(o["searchPort"]) ?? DefaultSearch;
                }
            }
            catch { return cache; }   // gerade im Schreiben: beim nächsten Mal noch einmal
            cache = (stamp, swap, mcp, search);
            return cache;
        }
    }

    private static int? Valid(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue(out int p) && p is >= 1 and <= 65535 ? p : null;
}
