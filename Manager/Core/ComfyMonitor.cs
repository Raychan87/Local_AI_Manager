using System.Net.WebSockets;
using System.Text.Json;

namespace Local_AI_Manager;

internal sealed record ComfyState(bool Computing, int Queued, int? Step, int? Max, int Pass, bool Live);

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

    /// <summary>Mit ComfyUI verbinden (Adresse wie http://127.0.0.1:5801) oder mit null trennen.</summary>
    public void Connect(string? httpUrl)
    {
        if (httpUrl == address) return;
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
        address = httpUrl;
        lock (syncLock) { wsConnected = false; wsComputing = false; step = null; max = null; pass = 0; wsQueued = 0; }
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

        lock (syncLock)
        {
            bool computing = current > 0 || wsComputing;
            if (!queueOk) queued = Math.Max(0, wsQueued - (computing ? 1 : 0));
            return new ComfyState(computing, queued, computing ? step : null, computing ? max : null, pass, wsConnected);
        }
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
                        break;
                    case "executing":
                        if (Json.Field(data, "node") is null) { wsComputing = false; step = null; max = null; }
                        else wsComputing = true;
                        break;
                    case "progress":
                        int? v = (int?)Json.Number(data, "value"), m = (int?)Json.Number(data, "max");
                        if (v is int val)
                        {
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
