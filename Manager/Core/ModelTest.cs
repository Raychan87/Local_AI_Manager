using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Ergebnis eines Tests: Speicher nach dem Laden, Ladezeit, Prompt- und Ausgabe-Tempo (kurzer Lauf, 8k + 256).</summary>
internal sealed record TestResult(string Mode, double VramGb, double RamGb, double LoadSeconds,
                                  int PromptTokens, double PromptTps, int GenTokens, double GenTps, string Cmd, DateTime Time)
{
    /// <summary>Langer Lauf (12k + 1k) auf demselben Server – nur bei schnellen Modellen; null = nicht gelaufen.</summary>
    public TestSpeed? Long { get; init; }
}

/// <summary>Gemessenes Tempo eines Laufs: Prompt- und Antwort-Token mit Token pro Sekunde.</summary>
internal sealed record TestSpeed(int PromptTokens, double PromptTps, int GenTokens, double GenTps);

/// <summary>
/// Was getestet wird: Engine, Startbefehl (mit Makros wie in config.yaml), Prüfadresse und Betriebsart.
/// LongAllowed = der Kontext reicht für den langen Lauf (12k + 1k).
/// </summary>
internal sealed record TestRequest(string Kind, string Cmd, string HealthPath, string Mode, string? CmdStop, string Id = "test", string Name = "",
                                   string? Model = null, bool LongAllowed = true);

/// <summary>
/// „Testen“ im Modellfenster: startet den Server eines Modells selbst – außerhalb von llama-swap, auf einem freien Port, auch mit
/// ungespeicherten Einstellungen –, misst VRAM und RAM nach dem Laden (Unterschied zu vorher, für das ganze System), schickt
/// einen festen Prompt (~8k Token) und liest Prompt- und Ausgabe-Tempo (256 Token). Ist das Modell schnell (der lange Lauf
/// dauerte voraussichtlich höchstens LongMaxSeconds), folgt auf demselben Server ein zweiter Lauf mit ~12k Token Prompt und
/// 1024 Token Antwort – bei schnellen Modellen ist der kurze Lauf zu knapp für genaue Werte. Danach wird der Server beendet.
/// Vorher entlädt der Aufrufer alle Modelle in llama-swap. Ausgaben des Servers: Data\Logs\model-test.log.
/// </summary>
internal static class ModelTest
{
    public const int PromptTarget = 8192, GenTokens = 256;
    public const int LongPromptTarget = 12288, LongGenTokens = 1024;
    /// <summary>Höchste geschätzte Dauer des langen Laufs (aus dem Tempo des kurzen); länger = langsames Modell, kein langer Lauf.</summary>
    public const int LongMaxSeconds = 60;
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
        if (words.Count == 0) throw new Exception(Lang.T("test.noStartCommand"));
        string exe = words[0];
        if (exe.Contains('/') || exe.Contains('\\')) exe = Path.GetFullPath(Path.Combine(Paths.Root, exe));

        GpuInfo? gpuBefore = await SystemInfo.GpuAsync();
        (double ramBefore, _) = SystemInfo.Ram();

        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        using var log = new StreamWriter(LogFile, false, new UTF8Encoding(false)) { AutoFlush = true };
        object logLock = new();
        string? loadError = null;   // Basalt: „… did not load: <Grund>“; /health meldet danach trotzdem 200, dann endet der Server
        void Log(string? line)
        {
            if (line == null) return;
            if (LoadError(line) is string reason) Volatile.Write(ref loadError, reason);
            lock (logLock) log.WriteLine(line);
        }
        void ThrowIfNotLoaded() { if (Volatile.Read(ref loadError) is string reason) throw new Exception(Lang.T("test.didNotLoad", reason)); }
        Log($"{DateTime.Now:dd.MM.yyyy HH:mm:ss}  Test {req.Mode}: {cmd}");

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Paths.Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string w in words.Skip(1)) psi.ArgumentList.Add(w);
        // Basalt unter Linux: cuBLAS liegt neben dem Programm (in config.yaml über env gesetzt)
        if (req.Kind == Basalt.Kind && !OperatingSystem.IsWindows()) psi.Environment["LD_LIBRARY_PATH"] = Basalt.Bin;
        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => Log(e.Data);
        proc.ErrorDataReceived += (_, e) => Log(e.Data);
        try
        {
            progress.Report(Lang.T("test.startingTheServer"));
            if (!proc.Start()) throw new Exception(Lang.T("test.theServerCouldNot"));
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // ---- Laden abwarten
            string baseUrl = $"http://127.0.0.1:{port}";
            string shown = Lang.T("test.test") + (req.Name.Length > 0 ? req.Name : req.Id);
            Current = new RunningModel(req.Id, "starting", baseUrl, cmd, shown);
            var load = Stopwatch.StartNew();
            string? lastAnswer = null;   // Antwort der Prüfadresse – ins Protokoll, sobald sie sich ändert
            bool longPhase = false;      // Strata: Engine-Update, Tuning oder Download gesehen → Limit 2 Std. statt 15 Min.
            for (bool ready = false; !ready;)
            {
                ct.ThrowIfCancellationRequested();
                ThrowIfNotLoaded();
                if (proc.HasExited && req.Kind != "Strata")   // Strata: das Skript bleibt offen; ein Ende heißt Fehler
                    throw new Exception(Lang.T("test.theServerStoppedCode", proc.ExitCode));
                if (proc.HasExited) throw new Exception(Lang.T("test.strataCouldNotBe"));
                string? phase = StrataPhase.Of(cmd);
                if (phase != null && phase != Lang.T("status.strataEngineCheck")) longPhase = true;   // „prüft Engine“ kommt bei jedem Start
                if (load.Elapsed > TimeSpan.FromMinutes(longPhase ? 120 : 15)) throw new Exception(Lang.T("test.theModelWasNot"));
                // Strata nach Updates: Teile nachladen bzw. Tuning (dauert Minuten) statt nur „lade“
                progress.Report(phase != null
                    ? $"Strata {phase.TrimEnd(' ', '…')} … {load.Elapsed.TotalSeconds:0} s"
                    : Lang.T("test.loadingTheModel0", load.Elapsed.TotalSeconds));
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(5000);
                    using HttpResponseMessage r = await http.GetAsync(baseUrl + req.HealthPath, cts.Token);
                    ready = r.IsSuccessStatusCode;
                    string answer = $"{(int)r.StatusCode} {r.ReasonPhrase}";
                    if (answer != lastAnswer)
                    {
                        lastAnswer = answer;
                        Log(Lang.T("test.0HhMmSs", DateTime.Now, req.HealthPath, answer, Shorten(await r.Content.ReadAsStringAsync(ct))));
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
                if (!ready) await Task.Delay(1000, ct);
            }
            load.Stop();
            Current = Current with { Status = "ready" };
            string model = req.Model ?? await ModelNameAsync(baseUrl, ct) ?? "test";   // FastFlowLM: /v1/models nennt den ganzen Katalog

            // ---- Speicher nach dem Laden (kurz warten, bis alles zugeteilt ist)
            await Task.Delay(2000, ct);
            ThrowIfNotLoaded();
            GpuInfo? gpuAfter = await SystemInfo.GpuAsync();
            (double ramAfter, _) = SystemInfo.Ram();
            double vram = gpuBefore != null && gpuAfter != null ? Math.Max(0, (gpuAfter.VramUsedMb - gpuBefore.VramUsedMb) / 1024.0) : 0;
            double ram = Math.Max(0, ramAfter - ramBefore);
            Log(Lang.T("test.memoryVram00", vram, ram, load.Elapsed.TotalSeconds));

            // ---- Aufwärmen (kurz), dann der eigentliche Lauf
            progress.Report(Lang.T("test.warmingUp"));
            await ChatAsync(baseUrl, model, req.Kind, "Sag kurz Hallo.", 8, ct);
            progress.Report(Lang.T("test.testRunning0K", PromptTarget / 1024, GenTokens));
            TestSpeed s = await ChatAsync(baseUrl, model, req.Kind, Prompt(PromptTarget, 0), GenTokens, ct);
            Log(Lang.T("test.speed0KPrompt", PromptTarget / 1024, s.PromptTokens, s.PromptTps, s.GenTokens, s.GenTps));
            Remember(shown, s);

            // ---- Langer Lauf nur bei schnellen Modellen: geschätzte Dauer aus dem Tempo des kurzen Laufs
            TestSpeed? longRun = null;
            double estimate = s.PromptTps > 0 && s.GenTps > 0 ? LongPromptTarget / s.PromptTps + LongGenTokens / s.GenTps : double.MaxValue;
            if (!req.LongAllowed) Log(Lang.T("test.longRunSkippedThe"));
            else if (estimate > LongMaxSeconds) Log(Lang.T("test.longRunSkippedWould", Math.Min(estimate, 99999)));
            else
            {
                progress.Report(Lang.T("test.testRunning0K2", LongPromptTarget / 1024, LongGenTokens / 1024));
                longRun = await ChatAsync(baseUrl, model, req.Kind, Prompt(LongPromptTarget, 1), LongGenTokens, ct);
                Log(Lang.T("test.speed0KPrompt2", LongPromptTarget / 1024, longRun.PromptTokens, longRun.PromptTps) +
                    Lang.T("test.answer0TokensAt", longRun.GenTokens, longRun.GenTps));
                Remember(shown, longRun);
            }
            return new TestResult(req.Mode, vram, ram, load.Elapsed.TotalSeconds, s.PromptTokens, s.PromptTps, s.GenTokens, s.GenTps,
                                  req.Cmd, DateTime.Now) { Long = longRun };
        }
        finally
        {
            progress.Report(Lang.T("test.stoppingTheTestServer"));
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
            log(Lang.T("test.0HhMmSs2", DateTime.Now, cmdStop));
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
            log(Lang.T("test.stopFinishedCode0", p.ExitCode));
        }
        catch (Exception ex) { log(Lang.T("test.stopFailed") + ex.Message); }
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

    /// <summary>Lauf als „letzte Anfrage“ für das Statusfenster merken.</summary>
    private static void Remember(string shown, TestSpeed s) =>
        LastRequest = new TextLast(shown, s.PromptTokens, s.PromptTokens, 0, s.PromptTps, s.PromptTps > 0 ? s.PromptTokens / s.PromptTps : null,
                                   s.GenTokens, s.GenTps, s.GenTps > 0 ? s.GenTokens / s.GenTps : null, DateTime.Now);

    /// <summary>
    /// Fester Text mit rund target Token (eine Zeile ≈ 32 Token): nummerierte, verschiedene Sätze, danach die Aufgabe.
    /// variant ändert schon den Anfang, damit der zweite Lauf nichts aus dem Präfix-Cache des ersten übernimmt.
    /// </summary>
    private static string Prompt(int target, int variant)
    {
        string[] things = { "Brücken", "Brot", "Lieder", "Uhren", "Boote", "Gärten", "Bücher", "Lampen", "Körbe", "Teppiche" };
        string[] places = { "an einem Fluss", "in den Bergen", "am Meer", "im Wald", "auf einer Insel", "in der Ebene", "an einem See" };
        var sb = new StringBuilder(variant == 0 ? "Hier ist eine Liste erfundener Orte:\n" : "Dies ist ein Verzeichnis ausgedachter Dörfer:\n");
        int lines = target / 32, shift = variant * 5;
        for (int i = 1; i <= lines; i++)
            sb.Append($"{i}. Der Ort Nummer {i} liegt {places[(i + shift) % places.Length]}; dort leben {(i + shift) * 37 % 900 + 100} Menschen, die vor allem " +
                      $"{things[(i + shift) % things.Length]} und {things[(i * 3 + 1 + shift) % things.Length]} herstellen und jedes Jahr im Monat {(i + shift) % 12 + 1} ein Fest feiern.\n");
        sb.Append("\nSchreibe nun eine lange, ausführliche Geschichte über eine Reise durch diese Orte. Höre nicht vorzeitig auf.");
        return sb.ToString();
    }

    /// <summary>
    /// Anfrage mit Streaming. Bevorzugt die genauen Zeiten von llama.cpp („timings“); sonst: Prompt-Tempo = Prompt-Token bis
    /// zum ersten Token, Ausgabe-Tempo = weitere Token ab dem ersten. Denk-Token (reasoning) zählen mit.
    /// </summary>
    private static async Task<TestSpeed> ChatAsync(string baseUrl, string model, string kind, string prompt, int maxTokens, CancellationToken ct)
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
        {
            string answer = await r.Content.ReadAsStringAsync(ct);
            ManagerLog.Event($"Modelltest, Antwort {(int)r.StatusCode}: {answer}");
            throw new Exception(ServerError((int)r.StatusCode, answer));
        }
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
        return new TestSpeed(promptTokens, ppTps.Value, genTokens, genTps.Value);
    }

    /// <summary>Erster Eintrag einer Liste oder null – JsonArray[0] wirft bei leerer Liste.</summary>
    private static JsonNode? First(JsonNode? n) => n is JsonArray a && a.Count > 0 ? a[0] : null;
    private static bool Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrEmpty(s);
    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? (int)d : null;
    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? d : null;
    /// <summary>Fehlerantwort lesbar: Text aus error.message; zu wenig Speicher für den Kontext (Basalt) in eigenen Worten.</summary>
    internal static string ServerError(int status, string answer)
    {
        string text = answer;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(answer);
            if (Json.Field(doc.RootElement, "error") is JsonElement e && e.ValueKind == JsonValueKind.Object && Json.Text(e, "message") is string message) text = message;
        }
        catch (JsonException) { }   // kein JSON: Text zeigen, wie er ist
        return ContextError(text) ?? Lang.T("test.theServerAnswersWith", status) + Shorten(text);
    }

    /// <summary>Grund aus der Serverzeile „[server] error: NAME did not load: GRUND“ (Basalt); null = andere Zeile.</summary>
    internal static string? LoadError(string line) =>
        Regex.Match(line, @"^\[server\] error: .*?did not load: (.+)$") is { Success: true } m ? ContextError(m.Groups[1].Value) ?? Shorten(m.Groups[1].Value) : null;

    /// <summary>Basalt: zu wenig VRAM für den Kontext, in eigenen Worten; null = andere Meldung.</summary>
    private static string? ContextError(string text)
    {
        Match m = Regex.Match(text, @"--max-context (\d+) needs (\d+) MiB, (\d+) MiB available");
        if (!m.Success) return null;
        string gb(int group) => (long.Parse(m.Groups[group].Value) / 1024.0).ToString("0.0", CultureInfo.CurrentCulture) + " GB";
        return Lang.T("test.contextTooLarge", long.Parse(m.Groups[1].Value) / 1024 + "k", gb(2), gb(3));
    }

    private static string Shorten(string s) => s.Length > 300 ? s[..300] + " …" : s;
}

/// <summary>Gespeicherte Tests je Modell und Betriebsart, in Config\model-tests.json.</summary>
internal static class ModelTests
{
    private static string FileName => Path.Combine(Paths.Root, "Config", "model-tests.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static Dictionary<string, Dictionary<string, TestResult>> All()
    {
        try
        {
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
