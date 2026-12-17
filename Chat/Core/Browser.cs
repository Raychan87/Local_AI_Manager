using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>
/// Ein sichtbares Browserfenster, das die KI über das DevTools-Protokoll (CDP) steuert. Windows: WebView2-Fenster im Chat
/// (Windows\BrowserWindow.cs), Linux: installiertes Chromium (<see cref="ChromiumPage"/>). Beide mit eigenem, dauerhaftem
/// Profil (Cookies, Anmeldungen), getrennt vom normalen Browser des Nutzers (Entscheidung des Nutzers 11.12.2026).
/// </summary>
internal interface IBrowserPage : IDisposable
{
    /// <summary>Fenster noch offen und erreichbar (der Nutzer kann es jederzeit schließen).</summary>
    bool Alive { get; }

    /// <summary>CDP-Befehl ausführen (z. B. „Page.navigate“); Rückgabe: das Ergebnis-Objekt. Fehler → Ausnahme.</summary>
    Task<JsonObject> CallAsync(string method, JsonObject parameters, CancellationToken ct);

    /// <summary>Kennung des geladenen Werbeblockers (für seine Einstellungsseite); null = aus oder nicht geladen.</summary>
    Task<string?> AdBlockIdAsync(CancellationToken ct);

    /// <summary>Fenster nach vorn holen.</summary>
    void BringToFront();

    /// <summary>
    /// Download der Seite: Rückfrage und Ziel (voller Pfad) oder null = abbrechen. null-Handler = Downloads abbrechen.
    /// Windows hält den Download dafür an; Linux (Chromium) blockiert Downloads ganz (Rückfrage dort noch nicht möglich).
    /// </summary>
    Func<BrowserDownload, Task<string?>>? Download { get; set; }
}

/// <summary>Ein Download im Browser der KI: Adresse, vorgeschlagener Dateiname, Größe (falls bekannt).</summary>
internal sealed record BrowserDownload(string Url, string Name, long? Size);

/// <summary>
/// Linux (und als Rückfall überall): Chromium/Chrome/Edge als eigenes Programm mit Fenster, gesteuert über die
/// Debugging-Schnittstelle (nur 127.0.0.1, zufälliger Port). Ein Tab, eine WebSocket-Verbindung.
/// </summary>
internal sealed class ChromiumPage : IBrowserPage
{
    private readonly Process process;
    private int port;
    private bool adBlock;
    private readonly ClientWebSocket socket = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> pending = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly CancellationTokenSource closing = new();
    private int nextId;

    private ChromiumPage(Process process) => this.process = process;

    /// <summary>Unter Linux ungenutzt: Downloads sind gesperrt (siehe StartAsync).</summary>
    public Func<BrowserDownload, Task<string?>>? Download { get; set; }

    public bool Alive
    {
        get
        {
            try { return !process.HasExited && socket.State == WebSocketState.Open; }
            catch { return false; }
        }
    }

    /// <summary>Browser starten und mit seinem ersten Tab verbinden. Fehler → Ausnahme mit Text für die KI.</summary>
    /// <param name="adBlock">Ordner der Erweiterung uBlock Origin Lite; null = ohne.</param>
    public static async Task<ChromiumPage> StartAsync(string profile, string? adBlock, CancellationToken ct)
    {
        string exe = WebTools.Browser() ?? throw new InvalidOperationException(OperatingSystem.IsWindows()
            ? Lang.T("browser.notFound.windows")
            : Lang.T("browser.notFound.linux"));
        // Chromium als Snap darf nur in ~/snap/chromium schreiben, nicht in versteckte Ordner wie ~/.config
        if (!OperatingSystem.IsWindows() && ResolveLink(exe).Contains("/snap/", StringComparison.Ordinal))
        {
            string common = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "snap", "chromium", "common");
            profile = Path.Combine(common, "local-ai-browser");
            // die Erweiterung ebenfalls dorthin kopieren, sonst kann der Snap sie nicht lesen
            if (adBlock != null) adBlock = CopyFolder(adBlock, Path.Combine(common, "local-ai-ublock"));
        }
        Directory.CreateDirectory(profile);
        string portFile = Path.Combine(profile, "DevToolsActivePort");
        try { File.Delete(portFile); } catch { }

        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = false };
        foreach (string a in new[]
                 {
                     "--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1", "--user-data-dir=" + profile,
                     "--no-first-run", "--no-default-browser-check", "--window-size=1280,900",
                 })
            psi.ArgumentList.Add(a);
        if (adBlock != null) psi.ArgumentList.Add("--load-extension=" + adBlock);
        psi.ArgumentList.Add("about:blank");
        Process p = Process.Start(psi) ?? throw new InvalidOperationException(Lang.T("browser.noStart"));
        var page = new ChromiumPage(p) { adBlock = adBlock != null };
        try
        {
            // Port steht in DevToolsActivePort im Profil (Zeile 1), sobald die Schnittstelle bereit ist
            int port = 0;
            for (int i = 0; i < 60 && port == 0; i++)
            {
                if (p.HasExited) throw new InvalidOperationException(Lang.T("browser.exited"));
                try { if (File.Exists(portFile)) int.TryParse(File.ReadLines(portFile).FirstOrDefault(), out port); } catch (IOException) { }
                if (port == 0) await Task.Delay(250, ct);
            }
            if (port == 0) throw new InvalidOperationException(Lang.T("browser.noDebugPort"));
            page.port = port;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            string? url = null;
            for (int i = 0; i < 20 && url == null; i++)
            {
                var list = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct)) as JsonArray;
                url = list?.FirstOrDefault(t => t?["type"]?.GetValue<string>() == "page"
                                                && t["url"]?.GetValue<string>()?.StartsWith("chrome-extension:", StringComparison.Ordinal) != true)
                          ?["webSocketDebuggerUrl"]?.GetValue<string>();
                if (url == null) await Task.Delay(250, ct);
            }
            if (url == null) throw new InvalidOperationException(Lang.T("browser.noTab"));
            await page.socket.ConnectAsync(new Uri(url), ct);
            _ = page.ReceiveLoopAsync();
            // Downloads blockieren: anhalten und nachfragen geht über CDP hier nicht (Windows/WebView2 fragt, siehe BrowserWindow)
            try { await page.CallAsync("Browser.setDownloadBehavior", new JsonObject { ["behavior"] = "deny" }, ct); }
            catch (Exception ex) { AppLog.Error("Browser der KI: Downloads nicht gesperrt: " + ex.Message); }
            return page;
        }
        catch
        {
            page.Dispose();
            throw;
        }
    }

    /// <summary>Ordner in einen festen Ordner kopieren (fester Ordner = gleiche Kennung der Erweiterung); Rückgabe: das Ziel.</summary>
    private static string CopyFolder(string from, string to)
    {
        string marker = to + ".txt", version = AdBlock.CurrentVersion() ?? "";
        if (File.Exists(Path.Combine(to, "manifest.json")) && File.Exists(marker) && File.ReadAllText(marker).Trim() == version) return to;
        if (Directory.Exists(to)) Directory.Delete(to, true);
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
        File.WriteAllText(marker, version);
        return to;
    }

    /// <summary>Kennung aus dem Service Worker der Erweiterung (chrome-extension://ID/js/background.js).</summary>
    public async Task<string?> AdBlockIdAsync(CancellationToken ct)
    {
        if (!adBlock || port == 0) return null;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var list = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct)) as JsonArray;
        string? url = list?.Select(t => t?["url"]?.GetValue<string>()).FirstOrDefault(u => u != null
            && u.StartsWith("chrome-extension://", StringComparison.Ordinal) && u.EndsWith("/js/background.js", StringComparison.Ordinal));
        return url?["chrome-extension://".Length..].Split('/')[0];
    }

    public void BringToFront()
    {
        try { _ = CallAsync("Page.bringToFront", new JsonObject(), CancellationToken.None); } catch { }
    }

    private static string ResolveLink(string path)
    {
        try { return new FileInfo(path).ResolveLinkTarget(true)?.FullName ?? path; }
        catch { return path; }
    }

    public async Task<JsonObject> CallAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref nextId);
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = answer;
        try
        {
            byte[] data = Encoding.UTF8.GetBytes(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString());
            await sendLock.WaitAsync(ct);
            try { await socket.SendAsync(data, WebSocketMessageType.Text, true, ct); }
            finally { sendLock.Release(); }
            using (ct.Register(() => answer.TrySetCanceled(ct)))
                return await answer.Task;
        }
        finally { pending.TryRemove(id, out _); }
    }

    /// <summary>Antworten den wartenden Aufrufen zuordnen; Ereignisse (ohne id) werden nicht gebraucht.</summary>
    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult r = await socket.ReceiveAsync(buffer, closing.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                JsonObject? o = null;
                try { o = JsonNode.Parse(message.ToArray()) as JsonObject; } catch { }
                message.SetLength(0);
                if (o?["id"] is JsonValue v && v.TryGetValue(out int id) && pending.TryGetValue(id, out var waiting))
                {
                    if (o["error"] is JsonObject error) waiting.TrySetException(new InvalidOperationException(error["message"]?.ToString() ?? Lang.T("browser.error")));
                    else waiting.TrySetResult(o["result"] as JsonObject ?? new JsonObject());
                }
            }
        }
        catch { }
        foreach (var w in pending.Values) w.TrySetException(new InvalidOperationException(Lang.T("browser.closed")));
    }

    public void Dispose()
    {
        closing.Cancel();
        try { socket.Dispose(); } catch { }
        try { if (!process.HasExited) process.Kill(true); } catch { }
        process.Dispose();
    }
}
