using System.Diagnostics;

namespace Local_AI_Manager;

/// <summary>
/// Bild-MCP als Dauerdienst: ComfyUI-MCP\comfy_mcp.py --http auf seinem Port (Einstellungen, Standard 9294; auch vom Notebook
/// erreichbar, Schutz per API-Key).
/// Läuft zusammen mit llama-swap: startet, wenn llama-swap läuft, und endet mit ihm. Gehört wie llama-swap zum Job-Objekt,
/// endet also auch, wenn der Local AI Manager hart beendet wird. Stürzt er ab, wird er nach kurzer Pause neu gestartet.
/// </summary>
internal sealed class ImageMcp : IDisposable
{
    public static int Port => LocalPorts.Mcp;

    private static string Python => Paths.Python;
    private static string Script => Path.Combine(Paths.Mcp, "comfy_mcp.py");
    private static string LogFile => Paths.Log("comfy-mcp.log");

    private readonly string key;
    private readonly HttpClient http = new HttpClient(new CurrentPortHandler(() => Port)) { BaseAddress = new Uri($"http://127.0.0.1:{Port}"), Timeout = TimeSpan.FromSeconds(2) };
    // Für Kartenbilder: der erste Abruf lädt ggf. erst von Civitai
    private readonly HttpClient slowHttp = new HttpClient(new CurrentPortHandler(() => Port)) { BaseAddress = new Uri($"http://127.0.0.1:{Port}"), Timeout = TimeSpan.FromSeconds(60) };
    private readonly object logLock = new();
    private Process? process;
    private StreamWriter? log;
    private string? pendingHeader;   // Kopfzeile des laufenden Starts, bis die erste Zeile kommt
    private DateTime nextAttempt = DateTime.MinValue;
    private DateTime startedAt;
    private int failedStarts;

    public ImageMcp(string key) => this.key = key;

    public bool Running => process is { HasExited: false };
    public bool Ready { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Jeden Takt: an llama-swap angleichen (starten/stoppen) und prüfen, ob der Dienst antwortet.</summary>
    public async Task SyncAsync(bool wanted)
    {
        if (!wanted)
        {
            if (process != null) Stop();
            Ready = false;
            Error = null;
            failedStarts = 0;
            nextAttempt = DateTime.MinValue;
            return;
        }
        if (!Running)
        {
            Ready = false;
            if (process != null)   // ungeplant beendet
            {
                int code = -1;
                try { code = process.ExitCode; } catch { }
                Error = $"beendet (Code {code}) – Details in Data\\Logs\\comfy-mcp.log";
                process.Dispose();
                process = null;
            }
            if (DateTime.Now >= nextAttempt) Launch();
            return;
        }
        Ready = await HealthAsync();
        if (Ready)
        {
            Error = null;
            if (DateTime.Now - startedAt > TimeSpan.FromMinutes(1)) failedStarts = 0;
        }
    }

    /// <summary>Von Hand neu starten (Menü), z. B. nach Änderungen an comfy_mcp.py.</summary>
    public void Restart()
    {
        Stop();
        failedStarts = 0;
        Error = null;
        nextAttempt = DateTime.MinValue;
    }

    private async Task<bool> HealthAsync()
    {
        try
        {
            using HttpResponseMessage r = await http.GetAsync("/health");
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Kartenbild einer Figur (JPEG, 320 px) wie im Chat: reference.* bzw. Vorschau von Civitai (lädt der Bild-MCP
    /// beim ersten Mal und speichert sie als preview.* im Figur-Ordner). NsfwLevel wie bei Civitai; null = kein Bild
    /// oder Bild-MCP nicht bereit.</summary>
    public async Task<(byte[] Data, int NsfwLevel)?> CharacterImageAsync(string name, CancellationToken ct)
    {
        if (!Ready) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/characters/" + Uri.EscapeDataString(name) + "/image");
            if (key.Length > 0) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            using HttpResponseMessage r = await slowHttp.SendAsync(request, ct);
            if (!r.IsSuccessStatusCode) return null;
            int level = r.Headers.TryGetValues("X-Nsfw-Level", out var v) && int.TryParse(v.FirstOrDefault(), out int l) ? l : 1;
            return (await r.Content.ReadAsByteArrayAsync(ct), level);
        }
        catch { return null; }
    }

    private void Launch()
    {
        // Nach Fehlstarts länger warten: 5 s, 10 s, … höchstens 60 s
        failedStarts++;
        nextAttempt = DateTime.Now.AddSeconds(Math.Min(60, 5 * failedStarts));
        if (!File.Exists(Python)) { Error = "Python von ComfyUI fehlt: " + Python; return; }
        if (!File.Exists(Script)) { Error = "comfy_mcp.py fehlt: " + Script; return; }
        if (!LocalPorts.IsFree(Port)) { Error = $"Port {Port} ist belegt – in den Einstellungen des Managers einen anderen wählen."; return; }
        try
        {
            lock (logLock)
            {
                log?.Dispose();
                var info = new FileInfo(LogFile);
                bool append = info.Exists && info.Length < 1_000_000;   // Absturzgrund bleibt beim Neustart erhalten
                log = new StreamWriter(LogFile, append, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                // Kopfzeile erst vor der ersten Ausgabe: der Dienst schreibt nur Warnungen und Fehler, ein
                // fehlerfreier Start hinterlässt so nichts im Protokoll.
                pendingHeader = $"===== Start {DateTime.Now:dd.MM.yyyy HH:mm:ss} (Port {Port}) =====";
            }
            var psi = new ProcessStartInfo(Python)
            {
                WorkingDirectory = Path.GetDirectoryName(Script)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            // -I: keine fremden Pakete/Umgebung, -X utf8: Umlaute im Log
            foreach (string a in new[] { "-I", "-X", "utf8", Script, "--http", "--port", Port.ToString() })
                psi.ArgumentList.Add(a);
            if (key.Length > 0) psi.Environment["SWAP_KEY"] = key;   // nur für diesen Prozess, auch wenn der Key nur in config.yaml steht
            psi.Environment["SWAP_URL"] = SwapClient.Base;             // Port von llama-swap aus den Einstellungen (geht vor settings.json)

            var p = new Process { StartInfo = psi };
            DataReceivedEventHandler write = (_, e) =>
            {
                if (e.Data == null) return;
                lock (logLock)
                {
                    try
                    {
                        if (pendingHeader != null) { log?.WriteLine(pendingHeader); pendingHeader = null; }
                        log?.WriteLine(e.Data);
                    }
                    catch { }
                }
            };
            p.OutputDataReceived += write;
            p.ErrorDataReceived += write;
            p.Start();
            Job.Record(p);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            process = p;
            startedAt = DateTime.Now;
        }
        catch (Exception ex)
        {
            Error = "startet nicht: " + ex.Message;
        }
    }

    public void Stop()
    {
        Ready = false;
        Process? p = process;
        process = null;
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }   // samt ffmpeg, falls gerade aktiv
        try { p.WaitForExit(3000); } catch { }
        p.Dispose();
        lock (logLock)
        {
            if (pendingHeader == null)   // nur, wenn dieser Lauf etwas geschrieben hat
                try { log?.WriteLine($"===== Ende {DateTime.Now:dd.MM.yyyy HH:mm:ss} ====="); } catch { }
            pendingHeader = null;
            log?.Dispose();
            log = null;
        }
    }

    public void Dispose()
    {
        Stop();
        http.Dispose();
        slowHttp.Dispose();
    }
}
