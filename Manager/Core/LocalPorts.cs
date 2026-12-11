using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Local_AI_Manager;

// Gemeinsame Datei aller Local-AI-Programme: Manager, Chat und Translate haben je eine Kopie dieser Klasse
// (Manager schreibt, Chat und Translate lesen). Änderungen am Dateiformat bitte in allen drei Dateien machen.

/// <summary>
/// Ports von llama-swap und Bild-MCP auf diesem PC: Windows %APPDATA%\Local_AI\Config\ports.json, Linux ~/.config/Local_AI/Config/ports.json.
/// Der Manager stellt sie in seinen Einstellungen ein; Chat und Translate übernehmen sie, solange ihr Server 127.0.0.1 ist.
/// </summary>
internal static class LocalPorts
{
    public const int DefaultSwap = 9292, DefaultMcp = 9294, DefaultSearch = 9296;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", "Config", "ports.json");

    /// <summary>Port von llama-swap (beim Start gelesen, danach nur über <see cref="Save"/> geändert).</summary>
    public static int Swap { get; private set; } = DefaultSwap;

    /// <summary>Port des Bild-MCP.</summary>
    public static int Mcp { get; private set; } = DefaultMcp;

    /// <summary>Port von SearXNG (Suchdienst für den Chat), Standard 9296.</summary>
    public static int Search { get; private set; } = DefaultSearch;

    static LocalPorts()
    {
        try
        {
            if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject o)
            {
                Swap = Valid(o["swapPort"]) ?? DefaultSwap;
                Mcp = Valid(o["mcpPort"]) ?? DefaultMcp;
                Search = Valid(o["searchPort"]) ?? DefaultSearch;
            }
        }
        catch { }
    }

    private static int? Valid(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue(out int p) && p is >= 1 and <= 65535 ? p : null;

    /// <summary>Neue Ports speichern (Datei für Chat und Translate) und ab sofort verwenden.</summary>
    public static void Save(int swap, int mcp, int search)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, new JsonObject { ["swapPort"] = swap, ["mcpPort"] = mcp, ["searchPort"] = search }.ToJsonString(), new UTF8Encoding(false));
        File.Move(tmp, FilePath, true);
        Swap = swap;
        Mcp = mcp;
        Search = search;
    }

    /// <summary>Ist der Port frei (lässt sich auf allen Netzwerkkarten belegen)?</summary>
    public static bool IsFree(int port)
    {
        try
        {
            var l = new TcpListener(IPAddress.Any, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }
}

/// <summary>
/// Setzt bei jeder Anfrage an 127.0.0.1 den aktuellen Port ein. So bleiben die HttpClients gültig,
/// wenn der Port in den Einstellungen geändert wird (BaseAddress lässt sich nicht mehr ändern).
/// </summary>
internal sealed class CurrentPortHandler : DelegatingHandler
{
    private readonly Func<int> port;

    public CurrentPortHandler(Func<int> port) : base(new SocketsHttpHandler { UseProxy = false }) => this.port = port;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is Uri u && u.IsLoopback && u.Port != port())
            request.RequestUri = new UriBuilder(u) { Port = port() }.Uri;
        return base.SendAsync(request, cancellationToken);
    }
}
