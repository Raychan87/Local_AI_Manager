using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

internal sealed record RunningModel(string Id, string Status, string? Proxy, string? Cmd, string? Name = null)
{
    public bool Ready => Status == "ready";
    public bool Switching => Status is "starting" or "stopping";

    public string DisplayName => !string.IsNullOrWhiteSpace(Name) ? Name! : Id switch
    {
        "comfyui_auto" => "ComfyUI",
        "unsloth-ud-iq4_xs-v31" => "[Strata] Qwen3.8 Flash Next",
        _ => Id,
    };

    public string StatusText => Status switch
    {
        "ready" => Lang.T("status.ready"),
        // Strata: Update laden / Tuning statt nur „lädt“; Tor des Kapazitäts-Routers: wartet, bis ComfyUI fertig ist
        "starting" => StrataPhase.Of(Cmd) ?? GpuRouter.PhaseOf(Id) ?? Lang.T("status.loading"),
        "stopping" => Lang.T("status.stopping"),
        "stopped" => Lang.T("status.stopped"),
        "shutdown" => Lang.T("status.shutDown"),
        _ => Status,
    };
}

internal sealed record ModelEntry(string Id, string Name)
{
    public override string ToString() => Name;   // ohne eigenen Namen ist Name = Id
}

internal sealed record TokenInfo(string Model, double TokensPerSec, double PromptPerSec, int Output, int Input, DateTime? ToTime);

/// <summary>Zugriff auf llama-swap (Port aus den Einstellungen, Standard 9292) mit dem API-Key wie im Startmenü.</summary>
internal sealed class SwapClient : IDisposable
{
    public static int Port => LocalPorts.Swap;
    public static string Base => $"http://127.0.0.1:{Port}";

    private readonly HttpClient http;
    private readonly HttpClient httpLong;   // Modell vorladen kann mehrere Minuten dauern
    public string Key { get; }
    public bool TokenAvailable { get; private set; } = true;

    public SwapClient()
    {
        Key = ReadKey();
        // CurrentPortHandler: wird der Port in den Einstellungen geändert, gehen die Anfragen ohne neuen Client an den neuen Port
        http = new HttpClient(new CurrentPortHandler(() => Port)) { BaseAddress = new Uri(Base), Timeout = TimeSpan.FromSeconds(30) };
        httpLong = new HttpClient(new CurrentPortHandler(() => Port)) { BaseAddress = new Uri(Base), Timeout = TimeSpan.FromMinutes(10) };
        if (Key.Length > 0)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
            httpLong.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        }
    }

    public void Dispose()
    {
        http.Dispose();
        httpLong.Dispose();
    }

    /// <summary>Alle Modelle aus /v1/models (für die Auswahl im Statusfenster).</summary>
    public async Task<List<ModelEntry>?> ModelsAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(4000);
            string text = await http.GetStringAsync("/v1/models", cts.Token);
            using JsonDocument doc = JsonDocument.Parse(text);
            var list = new List<ModelEntry>();
            if (Json.Field(doc.RootElement, "data") is JsonElement data && data.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement e in data.EnumerateArray())
                {
                    string? id = Json.Text(e, "id");
                    if (string.IsNullOrEmpty(id) || list.Any(m => m.Id == id)) continue;
                    string? name = Json.Text(e, "name");
                    list.Add(new ModelEntry(id, string.IsNullOrWhiteSpace(name) ? id : name));
                }
            }
            return list;
        }
        catch { return null; }
    }

    /// <summary>Modell vorladen, wie der Knopf in der llama-swap-Oberfläche (GET /upstream/&lt;id&gt;/). null = ok.</summary>
    public async Task<string?> LoadAsync(string id)
    {
        try
        {
            using HttpResponseMessage r = await httpLong.GetAsync($"/upstream/{Uri.EscapeDataString(id)}/?_={DateTime.Now.Ticks}");
            return r.IsSuccessStatusCode || (int)r.StatusCode == 404 ? null : $"Status {(int)r.StatusCode}";
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>Ein einzelnes Modell entladen. null = ok.</summary>
    public async Task<string?> UnloadAsync(string id)
    {
        try
        {
            using HttpResponseMessage r = await httpLong.PostAsync($"/api/models/unload/{Uri.EscapeDataString(id)}", null);
            return r.IsSuccessStatusCode ? null : $"Status {(int)r.StatusCode}";
        }
        catch (Exception ex) { return ex.Message; }
    }

    // Reihenfolge: Umgebung, gespeicherter Key (AccessKeys), erster fester Eintrag unter apiKeys in config.yaml
    private static string ReadKey() => AccessKeys.Read("LLAMA_SWAP_KEY") ?? Setup.KeyFromConfig() ?? "";

    public async Task<bool> RunningAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(1500);
            using HttpResponseMessage r = await http.GetAsync("/health", cts.Token);
            return (int)r.StatusCode < 500;
        }
        catch { return false; }
    }

    public async Task<List<RunningModel>?> CurrentAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(3000);
            string text = await http.GetStringAsync("/running", cts.Token);
            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement? list = Json.Field(doc.RootElement, "running");
            var result = new List<RunningModel>();
            if (list is JsonElement arr && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement e in arr.EnumerateArray())
                {
                    string? id = Json.Text(e, "model");
                    if (string.IsNullOrEmpty(id)) continue;
                    result.Add(new RunningModel(id, Json.Text(e, "state") ?? "ready", Json.Text(e, "proxy"), Json.Text(e, "cmd"),
                        Json.Text(e, "name")));   // name aus config.yaml
                }
            }
            return result;
        }
        catch { return null; }
    }

    /// <summary>Letzte Anfrage an ein Textmodell (llama-swap /api/metrics/activity, wie die Seite "Activity" der Oberfläche).</summary>
    public async Task<TokenInfo?> LastTokensAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(4000);
            string? text = null;
            // neuere llama-swap-Versionen: /api/metrics/activity, ältere: /api/metrics
            foreach (string path in new[] { "/api/metrics/activity", "/api/metrics" })
            {
                using HttpResponseMessage r = await http.GetAsync(path, cts.Token);
                if (!r.IsSuccessStatusCode) continue;
                text = await r.Content.ReadAsStringAsync(cts.Token);
                break;
            }
            TokenAvailable = text != null;
            if (text == null) return null;
            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement list = doc.RootElement;
            if (list.ValueKind == JsonValueKind.Object)
            {
                JsonElement found = default;
                foreach (JsonProperty p in list.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Array) { found = p.Value; break; }
                list = found;
            }
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) return null;

            // neuester Eintrag: höchste id, sonst der letzte
            JsonElement updated = list[list.GetArrayLength() - 1];
            double best = double.MinValue;
            foreach (JsonElement e in list.EnumerateArray())
            {
                double? id = Json.Number(e, "id");
                if (id is double d && d > best) { best = d; updated = e; }
            }

            DateTime? time = null;
            if (DateTime.TryParse(Json.Text(updated, "timestamp"), out DateTime t)) time = t.ToLocalTime();
            JsonElement timings = Json.Field(updated, "timings") ?? default;   // llama-server-Werte, falls oben fehlend
            return new TokenInfo(
                Json.Text(updated, "model") ?? "?",
                Json.Number(updated, "tokens_per_second") ?? Json.Number(timings, "predicted_per_second") ?? -1,
                Json.Number(updated, "prompt_per_second") ?? Json.Number(timings, "prompt_per_second") ?? -1,
                (int)(Json.Number(updated, "output_tokens") ?? 0),
                (int)(Json.Number(updated, "input_tokens") ?? 0),
                time);
        }
        catch { return null; }
    }

    public async Task UnloadAsync()
    {
        try
        {
            using HttpResponseMessage r = await http.PostAsync("/api/models/unload", null);
            if (!r.IsSuccessStatusCode)
            {
                using HttpResponseMessage old = await http.GetAsync("/unload");   // ältere llama-swap-Versionen
            }
        }
        catch { }
        await Task.Run(() => Platform.StopStrata(30000));
    }

    /// <summary>Pfad von llama-swap (Windows llama-swap.exe, Linux llama-swap).</summary>
    public static string Exe => Path.Combine(Paths.SwapFolder, Platform.Exe("llama-swap"));

    public static bool ProcessRunning() => Process.GetProcessesByName("llama-swap").Length > 0;

    /// <summary>Beim letzten Start ausgeblendete Modelle mit Grund, z. B. "inkling-2-mini (Strata fehlt)".</summary>
    public static List<string> Hidden { get; private set; } = new();

    private static readonly object logLock = new();
    private static StreamWriter? swapLog;

    /// <summary>Letzte Ausgabezeile von llama-swap (für den Hinweis, wenn es gleich nach dem Start endet).</summary>
    public static string? LastLine { get; private set; }

    /// <summary>Exitcode, falls llama-swap seit dem letzten Start beendet ist.</summary>
    public static int? ExitCode { get; private set; }

    /// <summary>
    /// llama-swap unsichtbar starten (kein Konsolenfenster). Die Ausgabe landet in Data/Logs/llama-swap.log.
    /// Was llama-swap startet (Strata, ComfyUI, llama-server), erbt die unsichtbare Konsole.
    /// Arbeitsordner ist der Local_AI-Ordner: die Pfade in config.yaml (Tools/…, Data/…, Config/…) sind relativ dazu.
    /// Fehlt ein Teil (Strata, ComfyUI …), startet llama-swap mit config.aktiv.yaml, in der dessen Modelle ausgeblendet sind.
    /// </summary>
    public static bool Launch()
    {
        string exe = Exe;
        if (!File.Exists(exe) || !File.Exists(Paths.SwapConfig)) return false;
        string config = Setup.ActiveConfig(out List<string> disabled);
        Hidden = disabled;
        lock (logLock)
        {
            swapLog?.Dispose();
            swapLog = new StreamWriter(Paths.Log("llama-swap.log"), false,
                                       new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            // Steht immer im Log, auch wenn llama-swap selbst nichts mehr ausgibt
            swapLog.WriteLine($"[Manager {DateTime.Now:HH:mm:ss}] Start: \"{exe}\" --config \"{config}\" --listen 0.0.0.0:{Port}");
            LastLine = null;
            ExitCode = null;
        }
        // Ordner für store.path (Aktivität in SQLite) sicherheitshalber anlegen
        try { Directory.CreateDirectory(Path.Combine(Paths.Root, "Data", "llama-swap")); } catch { }
        var p = new Process
        {
            StartInfo = new ProcessStartInfo(exe, $"--config \"{config}\" --listen 0.0.0.0:{Port}")
            {
                WorkingDirectory = Paths.Root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        DataReceivedEventHandler write = (_, e) =>
        {
            if (e.Data == null) return;
            if (e.Data.Trim().Length > 0) LastLine = e.Data.Trim();
            lock (logLock) { try { swapLog?.WriteLine(e.Data); } catch { } }
        };
        p.OutputDataReceived += write;
        p.ErrorDataReceived += write;
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) =>
        {
            int code = -1;
            try { code = p.ExitCode; } catch { }
            ExitCode = code;
            lock (logLock) { try { swapLog?.WriteLine($"[Manager {DateTime.Now:HH:mm:ss}] llama-swap beendet, Exitcode {code}"); } catch { } }
        };
        try { p.Start(); }
        catch (Exception ex)
        {
            lock (logLock) { try { swapLog?.WriteLine($"[Manager] Start fehlgeschlagen: {ex.Message}"); } catch { } }
            throw;
        }
        Job.Record(p);   // endet der Local AI Manager (auch per Task-Manager), endet llama-swap mit
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return true;
    }

    public static void Exit()
    {
        foreach (Process p in Process.GetProcessesByName("llama-swap"))
        {
            Platform.Terminate(p);
            p.Dispose();
        }
    }
}
