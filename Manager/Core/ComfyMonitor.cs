using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Local_AI_Manager;

internal sealed record ComfyState(bool Computing, int Queued, int? Step, int? Max, int Pass, bool Live)
{
    /// <summary>Auftrag des Bild-MCP, zu dem der laufende ComfyUI-Auftrag gehört (null: unbekannt, z. B. direkt in ComfyUI).</summary>
    public string? Job { get; init; }
    /// <summary>Teil des Auftrags (1 … Parts) laut Plan des Bild-MCP; Parts 0 = kein Plan.</summary>
    public int Part { get; init; }
    public int Parts { get; init; }
    /// <summary>Anteil des ganzen Auftrags (0 … 0,99; 100 % zeigt erst „fertig“).</summary>
    public double Done { get; init; }
    /// <summary>Kachel im laufenden Teil (Kachel-Hochskalieren rechnet jede Kachel einzeln); Tiles 0/1 = keine Kacheln.</summary>
    public int Tile { get; init; }
    public int Tiles { get; init; }
}

/// <summary>
/// Beobachtet ComfyUI direkt über dessen eigenen Port (nicht über llama-swap),
/// damit die Abfragen den Entlade-Timer (ttl) von llama-swap nicht zurücksetzen.
/// Fortschritt per WebSocket, Warteschlange per /queue.
/// </summary>
internal sealed class ComfyMonitor : IDisposable
{
    private readonly object syncLock = new();
    private readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
    private readonly string clientId = Guid.NewGuid().ToString("N");
    private CancellationTokenSource? cts;
    private string? address;

    private bool wsConnected, wsComputing;
    private int? step, max;
    private int pass, wsQueued;
    // für den Plan des Bild-MCP: laufender Auftrag, Knoten mit Fortschritt, Neustarts im selben Knoten (Kacheln),
    // zuletzt erkannter Teil im Auftrag (-1: noch keiner)
    private string? promptId, node;
    private int restarts, lastIndex = -1;
    private DateTime planTime;
    private JsonNode? plan;

    /// <summary>Mit ComfyUI verbinden (Adresse wie http://127.0.0.1:5801) oder mit null trennen.</summary>
    public void Connect(string? httpUrl)
    {
        if (httpUrl == address) return;
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
        address = httpUrl;
        lock (syncLock) { wsConnected = false; wsComputing = false; step = null; max = null; pass = 0; wsQueued = 0; promptId = null; node = null; }
        if (httpUrl == null) return;

        cts = new CancellationTokenSource();
        string ws = httpUrl.Replace("https://", "wss://").Replace("http://", "ws://").TrimEnd('/') + "/ws?clientId=" + clientId;
        CancellationToken token = cts.Token;
        _ = Task.Run(() => LoopAsync(ws, token));
    }

    public async Task<ComfyState?> StateAsync()
    {
        string? a = address;
        if (a == null) return null;
        int current = 0, queued = 0;
        bool queueOk = false;
        try
        {
            string text = await http.GetStringAsync(a.TrimEnd('/') + "/queue");
            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement? r = Json.Field(doc.RootElement, "queue_running");
            JsonElement? p = Json.Field(doc.RootElement, "queue_pending");
            if (r is JsonElement ra && ra.ValueKind == JsonValueKind.Array) current = ra.GetArrayLength();
            if (p is JsonElement pa && pa.ValueKind == JsonValueKind.Array) queued = pa.GetArrayLength();
            queueOk = true;
        }
        catch { }

        JsonNode? jobs = ReadPlan();
        lock (syncLock)
        {
            bool computing = current > 0 || wsComputing;
            if (!queueOk) queued = Math.Max(0, wsQueued - (computing ? 1 : 0));
            var s = new ComfyState(computing, queued, computing ? step : null, computing ? max : null, pass, wsConnected);
            return computing ? WithPlan(s, jobs) : s;
        }
    }

    /// <summary>
    /// Plan des Bild-MCP (ComfyUI-MCP/comfy_job.json): je ComfyUI-Auftrag (prompt_id) der Auftrag des Bild-MCP, die Zahl
    /// der Teile davor (offset) und die Knoten mit Fortschritt in Reihenfolge (nodes) samt Kachelzahl (subs).
    /// </summary>
    private JsonNode? ReadPlan()
    {
        try
        {
            string file = Path.Combine(Paths.Mcp, "comfy_job.json");
            if (!File.Exists(file)) return plan = null;
            DateTime t = File.GetLastWriteTimeUtc(file);
            if (t != planTime) { plan = JsonNode.Parse(File.ReadAllText(file)); planTime = t; }
            return plan;
        }
        catch { return plan; }   // wird gerade geschrieben: alter Stand
    }

    /// <summary>Laufenden Knoten dem Plan zuordnen: Teil x/N, Kachel und Anteil am ganzen Auftrag (unter syncLock).</summary>
    private ComfyState WithPlan(ComfyState s, JsonNode? jobs)
    {
        if (promptId == null || jobs?["prompts"]?[promptId] is not JsonObject p) return s;
        string? job = p["job"]?.GetValue<string>();
        int offset = p["offset"]?.GetValue<int>() ?? 0;
        var nodes = (p["nodes"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? new();
        var subs = (p["subs"] as JsonArray)?.Select(n => n?.GetValue<int>() ?? 1).ToList() ?? new();
        int parts = Math.Max(offset + nodes.Count, job != null ? jobs["jobs"]?[job]?["parts"]?.GetValue<int>() ?? 0 : 0);
        if (parts <= 0) return s with { Job = job };

        int i = node != null ? nodes.IndexOf(node) : -1;
        if (i >= 0) lastIndex = i;
        else i = lastIndex;   // anderer Knoten (z. B. Dekodieren): der letzte Teil ist fertig gerechnet
        double within = 0;
        int tile = 0, tiles = 0;
        if (i >= 0 && node == nodes[i])
        {
            tiles = i < subs.Count ? Math.Max(1, subs[i]) : 1;
            tile = Math.Min(restarts, tiles - 1) + 1;
            double stepShare = step is int v && max is int m && m > 0 ? (double)v / m : 0;
            within = (tile - 1 + stepShare) / tiles;
        }
        else if (i >= 0) within = 1;
        int part = i >= 0 ? offset + i + 1 : Math.Min(parts, offset + (nodes.Count > 0 ? 1 : 0));
        double done = ((i >= 0 ? offset + i : offset) + within) / parts;
        return s with { Job = job, Part = Math.Max(1, part), Parts = parts, Done = Math.Min(0.99, done), Tile = tile, Tiles = tiles };
    }

    private async Task LoopAsync(string ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        while (!ct.IsCancellationRequested)
        {
            using (var sock = new ClientWebSocket())
            {
                try
                {
                    await sock.ConnectAsync(new Uri(ws), ct);
                    lock (syncLock) wsConnected = true;
                    using var text = new MemoryStream();
                    while (sock.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        text.SetLength(0);
                        WebSocketReceiveResult r;
                        do
                        {
                            r = await sock.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                            if (r.MessageType == WebSocketMessageType.Text) text.Write(buffer, 0, r.Count);
                        } while (!r.EndOfMessage && r.MessageType != WebSocketMessageType.Close);

                        if (r.MessageType == WebSocketMessageType.Close) break;
                        if (r.MessageType == WebSocketMessageType.Text && text.Length > 0)
                            HandleMessage(text.GetBuffer(), (int)text.Length);   // Binärnachrichten = Vorschaubilder, ignorieren
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
            lock (syncLock) { wsConnected = false; wsComputing = false; step = null; max = null; }
            try { await Task.Delay(3000, ct); } catch { break; }
        }
    }

    private void HandleMessage(byte[] payload, int length)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(payload, 0, length));
            JsonElement root = doc.RootElement;
            string? type = Json.Text(root, "type");
            JsonElement data = Json.Field(root, "data") ?? default;
            lock (syncLock)
            {
                switch (type)
                {
                    case "status":
                        JsonElement? st = Json.Field(data, "status");
                        JsonElement? ei = st is JsonElement s ? Json.Field(s, "exec_info") : null;
                        if (ei is JsonElement e && Json.Number(e, "queue_remaining") is double rest)
                        {
                            wsQueued = (int)rest;
                            if (rest == 0) { wsComputing = false; step = null; max = null; }
                        }
                        break;
                    case "execution_start":
                        wsComputing = true; step = null; max = null; pass = 0;
                        promptId = Json.Text(data, "prompt_id"); node = null; restarts = 0; lastIndex = -1;
                        break;
                    case "executing":
                        if (Json.Field(data, "node") is null) { wsComputing = false; step = null; max = null; }
                        else wsComputing = true;
                        break;
                    case "progress":
                        int? v = (int?)Json.Number(data, "value"), m = (int?)Json.Number(data, "max");
                        if (v is int val)
                        {
                            string? n = Json.Text(data, "node"), pid = Json.Text(data, "prompt_id");
                            if (pid != null && pid != promptId) { promptId = pid; node = null; restarts = 0; lastIndex = -1; }
                            if (n != node) restarts = 0;                      // nächster Knoten
                            else if (step is int last && val < last) restarts++;   // derselbe Knoten von vorn: nächste Kachel
                            node = n;
                            if (step is null || val < step) pass++;   // neuer Sampler-Durchgang (z. B. Hires-Fix)
                            step = val; max = m; wsComputing = true;
                        }
                        break;
                    case "execution_success":
                    case "execution_error":
                    case "execution_interrupted":
                        wsComputing = false; step = null; max = null;
                        break;
                }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        cts?.Cancel();
        cts?.Dispose();
        http.Dispose();
    }
}
