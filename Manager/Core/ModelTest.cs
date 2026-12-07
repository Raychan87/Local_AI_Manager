using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_KI_Manager;

/// <summary>Ergebnis eines Tests: Speicher nach dem Laden, Ladezeit, Prompt- und Ausgabe-Tempo.</summary>
internal sealed record TestResult(string Mode, double VramGb, double RamGb, double LoadSeconds,
                                  int PromptTokens, double PromptTps, int GenTokens, double GenTps, string Cmd, DateTime Time);

/// <summary>Was getestet wird: Engine, Startbefehl (mit Makros wie in config.yaml), Prüfadresse und Betriebsart.</summary>
internal sealed record TestRequest(string Kind, string Cmd, string HealthPath, string Mode, string? CmdStop, string Id = "test", string Name = "", string? Model = null);

/// <summary>
/// „Testen“ im Modellfenster: startet den Server eines Modells selbst – außerhalb von llama-swap, auf einem freien Port, auch mit
/// ungespeicherten Einstellungen –, misst VRAM und RAM nach dem Laden (Unterschied zu vorher, für das ganze System), schickt
/// einen festen Prompt (~8k Token) und liest Prompt- und Ausgabe-Tempo (256 Token). Danach wird der Server beendet.
/// Vorher entlädt der Aufrufer alle Modelle in llama-swap. Ausgaben des Servers: Data\Logs\model-test.log.
/// </summary>
internal static class ModelTest
{
    public const int PromptTarget = 8192, GenTokens = 256;
    private static readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };

    public static string LogFile => Path.Combine(Paths.Root, "Data", "Logs", "model-test.log");

    /// <summary>Makros aus config.yaml (Abschnitt macros:), z. B. llama → Tools/llama.cpp/llama-server.exe …</summary>
    public static Dictionary<string, string> Macros()
    {
        var m = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] lines = File.ReadAllLines(Paths.SwapConfig);
        int i = Array.FindIndex(lines, z => z.StartsWith("macros:", StringComparison.Ordinal));
        for (int k = i + 1; i >= 0 && k < lines.Length; k++)
        {
            string z = lines[k];
            if (z.Trim().Length == 0 || z.TrimStart().StartsWith('#')) continue;
            if (!char.IsWhiteSpace(z[0])) break;
            Match x = Regex.Match(z, @"^\s+""?([A-Za-z0-9_\-]+)""?\s*:\s*(.+?)\s*$");
            if (x.Success) m[x.Groups[1].Value] = Regex.Replace(x.Groups[2].Value, @"\s+#.*$", "").Trim('"');
        }
        return m;
    }

    /// <summary>${name}-Makros und ${PORT} einsetzen (Makros dürfen ${PORT} enthalten).</summary>
    public static string Expand(string cmd, int port)
    {
        Dictionary<string, string> macros = Macros();
        for (int round = 0; round < 5 && cmd.Contains("${"); round++)
            foreach (var (k, v) in macros) cmd = cmd.Replace("${" + k + "}", v);
        return cmd.Replace("${PORT}", port.ToString(CultureInfo.InvariantCulture));
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    /// <summary>Laufender Testserver – erscheint im Statusfenster wie ein geladenes Modell (Laden, Live-Tempo); sonst null.</summary>
    public static RunningModel? Current { get; private set; }

    /// <summary>Ergebnis des letzten Tests als „letzte Anfrage“ für das Statusfenster.</summary>
    public static TextLast? LastRequest { get; private set; }

    /// <summary>Test ausführen. progress bekommt kurze Zwischenstände; Abbruch über ct beendet den Server sofort.</summary>
    public static async Task<TestResult> RunAsync(TestRequest req, IProgress<string> progress, CancellationToken ct)
    {
        int port = FreePort();
        string cmd = Expand(req.Cmd, port);
        List<string> words = LlamaSettings.Words(cmd).Select(w => w.Length >= 2 && w[0] == '"' && w[^1] == '"' ? w[1..^1] : w).ToList();
        if (words.Count == 0) throw new Exception("Kein Startbefehl.");
        string exe = words[0];
        if (exe.Contains('/') || exe.Contains('\\')) exe = Path.GetFullPath(Path.Combine(Paths.Root, exe));

        GpuInfo? gpuBefore = await SystemInfo.GpuAsync();
        (double ramBefore, _) = SystemInfo.Ram();

        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        using var log = new StreamWriter(LogFile, false, new UTF8Encoding(false)) { AutoFlush = true };
        object logLock = new();
        void Log(string? line) { if (line != null) lock (logLock) log.WriteLine(line); }
        Log($"{DateTime.Now:dd.MM.yyyy HH:mm:ss}  Test {req.Mode}: {cmd}");

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Paths.Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string w in words.Skip(1)) psi.ArgumentList.Add(w);
        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => Log(e.Data);
        proc.ErrorDataReceived += (_, e) => Log(e.Data);
        try
        {
            progress.Report("starte den Server …");
            if (!proc.Start()) throw new Exception("Der Server ließ sich nicht starten.");
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // ---- Laden abwarten
            string baseUrl = $"http://127.0.0.1:{port}";
            string shown = "Test: " + (req.Name.Length > 0 ? req.Name : req.Id);
            Current = new RunningModel(req.Id, "starting", baseUrl, cmd, shown);
            var load = Stopwatch.StartNew();
            for (bool ready = false; !ready;)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited && req.Kind != "Strata")   // Strata: das Skript bleibt offen; ein Ende heißt Fehler
                    throw new Exception($"Der Server hat sich beendet (Code {proc.ExitCode}) – Details in Data\\Logs\\model-test.log.");
                if (proc.HasExited) throw new Exception("Strata ließ sich nicht starten – Details in Data\\Logs\\model-test.log.");
                if (load.Elapsed > TimeSpan.FromMinutes(15)) throw new Exception("Das Modell war nach 15 Minuten nicht geladen.");
                progress.Report($"lade das Modell … {load.Elapsed.TotalSeconds:0} s");
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(5000);
                    using HttpResponseMessage r = await http.GetAsync(baseUrl + req.HealthPath, cts.Token);
                    ready = r.IsSuccessStatusCode;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
                if (!ready) await Task.Delay(1000, ct);
            }
            load.Stop();
            Current = Current with { Status = "ready" };
            string model = req.Model ?? await ModelNameAsync(baseUrl, ct) ?? "test";   // FastFlowLM: /v1/models nennt den ganzen Katalog

            // ---- Speicher nach dem Laden (kurz warten, bis alles zugeteilt ist)
            await Task.Delay(2000, ct);
            GpuInfo? gpuAfter = await SystemInfo.GpuAsync();
            (double ramAfter, _) = SystemInfo.Ram();
            double vram = gpuBefore != null && gpuAfter != null ? Math.Max(0, (gpuAfter.VramUsedMb - gpuBefore.VramUsedMb) / 1024.0) : 0;
            double ram = Math.Max(0, ramAfter - ramBefore);
            Log($"Speicher: VRAM +{vram:0.00} GB, RAM +{ram:0.00} GB, geladen in {load.Elapsed.TotalSeconds:0} s");

            // ---- Aufwärmen (kurz), dann der eigentliche Lauf
            progress.Report("wärme auf …");
            await ChatAsync(baseUrl, model, req.Kind, "Sag kurz Hallo.", 8, ct);
            progress.Report($"Test läuft: {PromptTarget / 1024}k Prompt + {GenTokens} Token Antwort …");
            Speed s = await ChatAsync(baseUrl, model, req.Kind, Prompt(), GenTokens, ct);
            Log($"Tempo: Prompt {s.PromptTokens} Token mit {s.PromptTps:0.0} t/s, Antwort {s.GenTokens} Token mit {s.GenTps:0.0} t/s");
            LastRequest = new TextLast(shown, s.PromptTokens, s.PromptTokens, 0, s.PromptTps, s.PromptTps > 0 ? s.PromptTokens / s.PromptTps : null,
                                       s.GenTokens, s.GenTps, s.GenTps > 0 ? s.GenTokens / s.GenTps : null, DateTime.Now);
            return new TestResult(req.Mode, vram, ram, load.Elapsed.TotalSeconds, s.PromptTokens, s.PromptTps, s.GenTokens, s.GenTps,
                                  req.Cmd, DateTime.Now);
        }
        finally
        {
            progress.Report("beende den Testserver …");
            if (Current != null) Current = Current with { Status = "stopping" };
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            if (req.CmdStop != null) await StopAsync(req.CmdStop, Log);
            try { await proc.WaitForExitAsync(new CancellationTokenSource(10000).Token); } catch { }
            Current = null;
        }
    }

    /// <summary>
    /// cmdStop (z. B. „strata launch --stop“) über die Shell ausführen, höchstens 60 Sekunden. Über die Shell, weil „strata“ unter
    /// Windows eine .cmd-Datei ist – ohne Shell startet sie nicht, und der Strata-Server bliebe geladen. Ausgabe ins Testprotokoll.
    /// </summary>
    private static async Task StopAsync(string cmdStop, Action<string?> log)
    {
        try
        {
            log($"{DateTime.Now:HH:mm:ss}  Beenden: {cmdStop}");
            ProcessStartInfo psi = Platform.Shell(cmdStop);
            psi.WorkingDirectory = Paths.Root;
            psi.RedirectStandardOutput = psi.RedirectStandardError = true;
            using var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (_, e) => log(e.Data);
            p.ErrorDataReceived += (_, e) => log(e.Data);
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            using var cts = new CancellationTokenSource(60000);
            await p.WaitForExitAsync(cts.Token);
            log($"Beenden fertig (Code {p.ExitCode}).");
        }
        catch (Exception ex) { log("Beenden fehlgeschlagen: " + ex.Message); }
    }

    private static async Task<string?> ModelNameAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage r = await http.GetAsync(baseUrl + "/v1/models", ct);
            if (!r.IsSuccessStatusCode) return null;
            JsonNode? j = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
            return First(j?["data"])?["id"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>Fester Text mit rund 8k Token: nummerierte, verschiedene Sätze (kein Wiederholungs-Cache), danach die Aufgabe.</summary>
    private static string Prompt()
    {
        string[] things = { "Brücken", "Brot", "Lieder", "Uhren", "Boote", "Gärten", "Bücher", "Lampen", "Körbe", "Teppiche" };
        string[] places = { "an einem Fluss", "in den Bergen", "am Meer", "im Wald", "auf einer Insel", "in der Ebene", "an einem See" };
        var sb = new StringBuilder("Hier ist eine Liste erfundener Orte:\n");
        for (int i = 1; i <= 256; i++)
            sb.Append($"{i}. Der Ort Nummer {i} liegt {places[i % places.Length]}; dort leben {i * 37 % 900 + 100} Menschen, die vor allem " +
                      $"{things[i % things.Length]} und {things[(i * 3 + 1) % things.Length]} herstellen und jedes Jahr im Monat {i % 12 + 1} ein Fest feiern.\n");
        sb.Append("\nSchreibe nun eine lange, ausführliche Geschichte über eine Reise durch diese Orte. Höre nicht vorzeitig auf.");
        return sb.ToString();
    }

    private sealed record Speed(int PromptTokens, double PromptTps, int GenTokens, double GenTps);

    /// <summary>
    /// Anfrage mit Streaming. Bevorzugt die genauen Zeiten von llama.cpp („timings“); sonst: Prompt-Tempo = Prompt-Token bis
    /// zum ersten Token, Ausgabe-Tempo = weitere Token ab dem ersten. Denk-Token (reasoning) zählen mit.
    /// </summary>
    private static async Task<Speed> ChatAsync(string baseUrl, string model, string kind, string prompt, int maxTokens, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
            ["max_tokens"] = maxTokens,
            ["temperature"] = 0.7,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (kind == "llama.cpp") { body["cache_prompt"] = false; body["ignore_eos"] = true; }   // nur llama-server kennt diese
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var clock = Stopwatch.StartNew();
        using HttpResponseMessage r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!r.IsSuccessStatusCode)
            throw new Exception($"Der Server antwortet mit {(int)r.StatusCode}: " + Shorten(await r.Content.ReadAsStringAsync(ct)));
        using var reader = new StreamReader(await r.Content.ReadAsStreamAsync(ct));
        double? first = null;
        int chunks = 0, promptTokens = 0, genTokens = 0;
        double? ppTps = null, genTps = null;
        while (await reader.ReadLineAsync(ct) is string line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") break;
            JsonNode? j;
            try { j = JsonNode.Parse(data); } catch (JsonException) { continue; }
            JsonNode? delta = First(j?["choices"])?["delta"];   // letzter Abschnitt (usage) hat leere choices
            if (delta != null && (Text(delta["content"]) || Text(delta["reasoning_content"]) || Text(delta["reasoning"])))
            {
                first ??= clock.Elapsed.TotalSeconds;
                chunks++;
            }
            if (j?["usage"] is JsonObject u)
            {
                promptTokens = Int(u["prompt_tokens"]) ?? promptTokens;
                genTokens = Int(u["completion_tokens"]) ?? genTokens;
            }
            if (j?["timings"] is JsonObject t)
            {
                ppTps = Num(t["prompt_per_second"]) ?? ppTps;
                genTps = Num(t["predicted_per_second"]) ?? genTps;
                promptTokens = Int(t["prompt_n"]) ?? promptTokens;
                genTokens = Int(t["predicted_n"]) ?? genTokens;
            }
        }
        double end = clock.Elapsed.TotalSeconds;
        if (genTokens == 0) genTokens = chunks;
        if (promptTokens == 0) promptTokens = prompt.Length / 4;   // grob, falls der Server keine Zahlen liefert
        double f = first ?? end;
        ppTps ??= f > 0 ? promptTokens / f : 0;
        genTps ??= genTokens > 1 && end > f ? (genTokens - 1) / (end - f) : 0;
        return new Speed(promptTokens, ppTps.Value, genTokens, genTps.Value);
    }

    /// <summary>Erster Eintrag einer Liste oder null – JsonArray[0] wirft bei leerer Liste.</summary>
    private static JsonNode? First(JsonNode? n) => n is JsonArray a && a.Count > 0 ? a[0] : null;
    private static bool Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrEmpty(s);
    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? (int)d : null;
    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? d : null;
    private static string Shorten(string s) => s.Length > 300 ? s[..300] + " …" : s;
}

/// <summary>Gespeicherte Tests je Modell und Betriebsart, in Config\model-tests.json (früher Data\, wird einmalig verschoben).</summary>
internal static class ModelTests
{
    private static string FileName => Path.Combine(Paths.Root, "Config", "model-tests.json");
    private static string OldFileName => Path.Combine(Paths.Root, "Data", "model-tests.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static Dictionary<string, Dictionary<string, TestResult>> All()
    {
        try
        {
            // Alter Ort Data\model-tests.json → Config (nur wenn es dort noch keine Datei gibt)
            if (!File.Exists(FileName) && File.Exists(OldFileName))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
                File.Move(OldFileName, FileName);
            }
            if (File.Exists(FileName))
                return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, TestResult>>>(File.ReadAllText(FileName)) ?? new();
        }
        catch { }
        return new();
    }

    public static void Remember(string id, TestResult r)
    {
        var all = All();
        if (!all.TryGetValue(id, out var modes)) all[id] = modes = new();
        modes[r.Mode] = r;
        Save(all);
    }

    public static void Forget(string id)
    {
        var all = All();
        if (all.Remove(id)) Save(all);
    }

    private static void Save(Dictionary<string, Dictionary<string, TestResult>> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            File.WriteAllText(FileName, JsonSerializer.Serialize(all, Options));
        }
        catch { }
    }
}
