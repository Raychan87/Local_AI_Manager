using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Local_AI_Manager;

/// <summary>
/// Weiterleitung für „ComfyUI (Browser)“: lauscht nur auf 127.0.0.1 und reicht jede Anfrage an llama-swap /comfyui/
/// weiter, mit dem API-Key als Bearer. So geht ComfyUI ohne Anmeldung im Browser auf (llama-swap ab v281 verlangt sie nach
/// jedem Neustart), und llama-swap sieht die Anfragen weiter (Entladen nach ttl, Tausch der Modelle).
/// Arbeitet auf TCP-Ebene, damit auch die WebSocket-Verbindung von ComfyUI durchgeht (Entscheidung des Nutzers 12.12.2026).
/// Schutz: nur Anfragen an 127.0.0.1/localhost mit diesem Port (gegen DNS-Rebinding) und keine von fremden Webseiten.
/// </summary>
internal sealed class ComfyProxy : IDisposable
{
    /// <summary>Fester Port, damit ComfyUI seine Einstellungen und offenen Workflows im Browser behält (je Adresse).</summary>
    public const int DefaultPort = 9297;

    private const string Prefix = "/comfyui";
    private const int MaxHead = 64 * 1024;

    private readonly Func<int> upstreamPort;
    private readonly Func<string> key;
    private TcpListener? listener;
    private CancellationTokenSource? stop;

    public ComfyProxy(Func<int> upstreamPort, Func<string> key)
    {
        this.upstreamPort = upstreamPort;
        this.key = key;
    }

    public int Port { get; private set; }

    public string Url => $"http://127.0.0.1:{Port}/";

    /// <summary>Starten, falls noch nicht geschehen (Port 9297, ist der belegt: ein freier).</summary>
    public void Start()
    {
        if (listener != null) return;
        TcpListener l;
        try
        {
            l = new TcpListener(IPAddress.Loopback, DefaultPort);
            l.Start();
        }
        catch (SocketException)
        {
            l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
        }
        listener = l;
        Port = ((IPEndPoint)l.LocalEndpoint).Port;
        stop = new CancellationTokenSource();
        _ = AcceptAsync(l, stop.Token);
    }

    public void Dispose()
    {
        stop?.Cancel();
        listener?.Stop();
        listener = null;
    }

    private async Task AcceptAsync(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(ct); }
            catch { return; }   // beendet
            _ = HandleAsync(client, ct);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                NetworkStream browser = client.GetStream();
                (byte[] head, byte[] rest)? request = await ReadHeadAsync(browser, ct);
                if (request is not var (headBytes, body)) return;
                string[] lines = Encoding.Latin1.GetString(headBytes).Split("\r\n");
                string[] first = lines[0].Split(' ');
                if (first.Length != 3 || !first[1].StartsWith('/')) { await RespondAsync(browser, 400, "Bad Request"); return; }
                var headers = Headers(lines);
                if (!Allowed(headers)) { await RespondAsync(browser, 403, "Forbidden"); return; }

                int port = upstreamPort();
                string upstreamHost = $"127.0.0.1:{port}";
                bool upgrade = Get(headers, "Upgrade") != null && (Get(headers, "Connection") ?? "").Contains("upgrade", StringComparison.OrdinalIgnoreCase);
                string path = first[1] == Prefix || first[1].StartsWith(Prefix + "/") || first[1].StartsWith(Prefix + "?")
                    ? first[1] : Prefix + first[1];

                var head = new StringBuilder($"{first[0]} {path} {first[2]}\r\n");
                foreach (var (name, value) in headers)
                {
                    if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Connection", StringComparison.OrdinalIgnoreCase) || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string v = value;
                    // ComfyUI vergleicht Origin mit Host: beide auf llama-swap umschreiben
                    if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) v = $"http://{upstreamHost}";
                    else if (name.Equals("Referer", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out Uri? r))
                        v = $"http://{upstreamHost}{Prefix}{r.PathAndQuery}";
                    head.Append($"{name}: {v}\r\n");
                }
                head.Append($"Host: {upstreamHost}\r\n");
                if (key() is { Length: > 0 } k) head.Append($"Authorization: Bearer {k}\r\n");
                // ohne Upgrade: eine Anfrage je Verbindung, sonst liefe die nächste Anfrage ungeprüft und ohne Umschreiben durch
                head.Append(upgrade ? "Connection: Upgrade\r\n\r\n" : "Connection: close\r\n\r\n");

                using var server = new TcpClient();
                await server.ConnectAsync(IPAddress.Loopback, port, ct);
                NetworkStream swap = server.GetStream();
                await swap.WriteAsync(Encoding.Latin1.GetBytes(head.ToString()), ct);
                if (body.Length > 0) await swap.WriteAsync(body, ct);

                using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task up = CopyAsync(browser, swap, done.Token);
                Task down = DownAsync(swap, browser, upgrade, port, done.Token);
                // WebSocket: bis eine Seite schließt; sonst bis llama-swap die Antwort fertig geschickt hat
                if (upgrade) await Task.WhenAny(up, down);
                else await down;
                done.Cancel();
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    /// <summary>Antwort von llama-swap an den Browser: Kopf umschreiben (Weiterleitungen, Cookie-Pfade), dann durchreichen.</summary>
    private static async Task DownAsync(NetworkStream swap, NetworkStream browser, bool upgrade, int port, CancellationToken ct)
    {
        (byte[] head, byte[] rest)? response = await ReadHeadAsync(swap, ct);
        if (response is not var (headBytes, body)) return;
        string[] lines = Encoding.Latin1.GetString(headBytes).Split("\r\n");
        var head = new StringBuilder(lines[0] + "\r\n");
        bool switching = lines[0].Contains(" 101 ");
        foreach (var (name, value) in Headers(lines))
        {
            string v = value;
            if (name.Equals("Location", StringComparison.OrdinalIgnoreCase))
            {
                v = v.Replace($"http://127.0.0.1:{port}", "").Replace($"http://localhost:{port}", "");
                if (v == Prefix || v.StartsWith(Prefix + "/") || v.StartsWith(Prefix + "?"))
                {
                    v = v[Prefix.Length..];
                    if (!v.StartsWith('/')) v = "/" + v;
                }
            }
            else if (name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
                v = v.Replace("Path=" + Prefix + "/", "Path=/", StringComparison.OrdinalIgnoreCase).Replace("Path=" + Prefix, "Path=/", StringComparison.OrdinalIgnoreCase);
            else if (!switching && (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)))
                continue;
            head.Append($"{name}: {v}\r\n");
        }
        if (!switching) head.Append("Connection: close\r\n");
        head.Append("\r\n");
        await browser.WriteAsync(Encoding.Latin1.GetBytes(head.ToString()), ct);
        if (body.Length > 0) await browser.WriteAsync(body, ct);
        await CopyAsync(swap, browser, ct);
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken ct)
    {
        try { await from.CopyToAsync(to, 81920, ct); }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>Kopfzeilen bis zur Leerzeile lesen; rest = schon gelesene Bytes danach (Anfang des Inhalts).</summary>
    private static async Task<(byte[] head, byte[] rest)?> ReadHeadAsync(Stream s, CancellationToken ct)
    {
        var buffer = new byte[MaxHead];
        int filled = 0;
        while (filled < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(filled), ct);
            if (n == 0) return null;
            int from = Math.Max(0, filled - 3);
            filled += n;
            int end = buffer.AsSpan(from, filled - from).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                end += from;
                return (buffer[..end], buffer[(end + 4)..filled]);
            }
        }
        return null;   // Kopf zu groß
    }

    private static List<(string Name, string Value)> Headers(string[] lines)
    {
        var list = new List<(string, string)>();
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) list.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return list;
    }

    private static string? Get(List<(string Name, string Value)> headers, string name) =>
        headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>Nur der eigene Browser-Tab: Host = diese Adresse, keine Anfrage, die eine fremde Seite ausgelöst hat.</summary>
    private bool Allowed(List<(string Name, string Value)> headers)
    {
        string[] own = { $"127.0.0.1:{Port}", $"localhost:{Port}" };
        if (Get(headers, "Host") is not string host || !own.Contains(host, StringComparer.OrdinalIgnoreCase)) return false;
        if (Get(headers, "Sec-Fetch-Site") is string site && site is not ("none" or "same-origin")) return false;
        if (Get(headers, "Origin") is string origin && !own.Any(o => origin.Equals("http://" + o, StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    private static async Task RespondAsync(Stream s, int code, string text) =>
        await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {text}\r\nContent-Type: text/plain\r\nContent-Length: {text.Length}\r\nConnection: close\r\n\r\n{text}"));
}
