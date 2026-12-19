using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <param name="Name">Anzeigename; bei externen Modellen „Anbieter · Modell“.</param>
/// <param name="Label">Name des Modells ohne Anbieter (für die gruppierte Auswahl).</param>
/// <param name="Context">Kontextgröße in Token, falls bekannt (externe Anbieter; lokale trägt der Chat beim Antworten ein).</param>
/// <param name="Provider">Name des externen Anbieters; null = llama-swap.</param>
/// <param name="Video">Versteht Videos (bekommt Animationen als Video statt als 12 Einzelbilder).</param>
internal sealed record ModelInfo(string Id, string Name, bool Vision, string? Description, string? Label = null, int? Context = null, string? Provider = null,
                                 bool Video = false)
{
    public bool External => Provider != null;
}

internal sealed record RunningModel(string Id, string State, string? Name);

internal sealed class ResponseResult
{
    public StringBuilder Text { get; } = new();
    public StringBuilder Thinking { get; } = new();
    public List<ToolCall> ToolCalls { get; } = new();
    public string? FinishReason { get; set; }
    public Stats Stats { get; } = new();
}

/// <summary>
/// OpenAI-kompatible API von llama-swap (Port 9292) – auch übers Netz. Anfragen an Modelle externer Anbieter
/// („@anbieter/modell“) gehen an deren Adresse mit deren Key.
/// </summary>
internal sealed class LlmClient : IDisposable
{
    private readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    /// <summary>Für externe Anbieter: ohne Standard-Header, damit der Key von llama-swap nie an einen fremden Dienst geht.</summary>
    private readonly HttpClient externalHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private string baseUrl = "";

    public void Configure(string baseAddress, string key)
    {
        baseUrl = baseAddress.TrimEnd('/');
        http.DefaultRequestHeaders.Authorization = key.Length > 0 ? new AuthenticationHeaderValue("Bearer", key) : null;
    }

    public void Dispose()
    {
        http.Dispose();
        externalHttp.Dispose();
    }

    /// <summary>
    /// Stand comfyui_auto in der letzten Modellliste? Der Manager blendet den Eintrag aus, wenn ComfyUI nicht installiert ist.
    /// </summary>
    public bool ComfyListed { get; private set; }

    public async Task<List<ModelInfo>> GetModelsAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(8000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/v1/models", cts.Token);
        if ((int)r.StatusCode == 401) throw new Exception(Lang.T("llm.badKey"));
        r.EnsureSuccessStatusCode();
        JsonNode? j = JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        var list = new List<ModelInfo>();
        ComfyListed = false;
        foreach (JsonNode? m in j?["data"]?.AsArray() ?? new JsonArray())
        {
            string? id = m?["id"]?.GetValue<string>();
            if (id == "comfyui_auto") ComfyListed = true;
            if (id == null || id == "comfyui_auto") continue;   // ComfyUI ist kein Chat-Modell
            // metadata aus config.yaml: llama-swap liefert sie unter meta.llamaswap (ältere Versionen direkt unter meta).
            // Schlüssel "vision" = Modell versteht Bilder, "video" = auch Videos (trägt der Manager ein).
            JsonNode? meta = m!["meta"];
            bool Flag(string key) => (meta?["llamaswap"]?[key] ?? meta?[key]) is JsonValue v && v.TryGetValue(out bool b) && b;
            string name = m["name"]?.GetValue<string>() is string n && n.Length > 0 ? n : id;
            list.Add(new ModelInfo(id, name, Flag("vision"), m["description"]?.ToString(), Video: Flag("video")));
        }
        return list.OrderBy(m => m.Name).ToList();
    }

    public async Task<List<RunningModel>> GetRunningAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(4000);
        JsonNode? j = JsonNode.Parse(await http.GetStringAsync(baseUrl + "/running", cts.Token));
        return (j?["running"]?.AsArray() ?? new JsonArray())
            .Select(m => new RunningModel(m?["model"]?.GetValue<string>() ?? "?", m?["state"]?.GetValue<string>() ?? "?",
                                          m?["name"]?.GetValue<string>() is string n && n.Length > 0 ? n : null)).ToList();
    }

    /// <summary>
    /// Kontextgröße eines Modells (llama.cpp und Strata melden sie unter /props). Nicht geladen oder unbekannt: null.
    /// Nur mit <paramref name="load"/> (beim Senden, dann wird es ohnehin gebraucht) wird dafür geladen.
    /// </summary>
    public async Task<int?> GetContextAsync(string modelId, CancellationToken ct, bool load = false)
    {
        try
        {
            if (!load && !(await GetRunningAsync(ct)).Any(m => m.Id == modelId && m.State == "ready")) return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (!load) cts.CancelAfter(4000);   // Laden kann Minuten dauern (Stopp bricht über ct ab)
            JsonNode? j = JsonNode.Parse(await http.GetStringAsync(baseUrl + "/upstream/" + Uri.EscapeDataString(modelId) + "/props", cts.Token));
            return j?["default_generation_settings"]?["n_ctx"] is JsonValue v && v.TryGetValue(out int n) && n > 0 ? n : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            AppLog.Info($"Kontextgröße von {modelId} nicht abfragbar: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Gestreamte Antwort. onText/onThinking: Teilstücke für die Anzeige. Eckdaten (Modell, Dauer, Token, Ergebnis) kommen
    /// ins Protokoll – der Inhalt nie.
    /// </summary>
    /// <param name="onProgress">Fortschritt beim Lesen des Prompts (nur lokale Modelle: llama.cpp und Strata, über return_progress).</param>
    public async Task<ResponseResult> StreamAsync(JsonObject request, Action<string> onText, Action<string> onThinking, CancellationToken ct,
                                                  Action<PromptProgress>? onProgress = null)
    {
        string modelId = request["model"]?.GetValue<string>() ?? "?";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ResponseResult result = await StreamCoreAsync(request, onText, onThinking, ct, onProgress);
            AppLog.Info($"Anfrage {modelId}: ok, {clock.Elapsed.TotalSeconds:0.0} s, Token ein {result.Stats.TokensIn?.ToString() ?? "?"} / " +
                        $"aus {result.Stats.TokensOut?.ToString() ?? "?"}" + (result.Stats.TokPerSec is double tps ? $", {tps:0.0} t/s" : "") +
                        (result.ToolCalls.Count > 0 ? $", {result.ToolCalls.Count} Werkzeug-Aufruf(e)" : "") +
                        (result.FinishReason is string fr && fr != "stop" && fr != "tool_calls" ? $", Ende: {fr}" : ""));
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            AppLog.Info($"Anfrage {modelId}: abgebrochen nach {clock.Elapsed.TotalSeconds:0.0} s");
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error($"Anfrage {modelId}: nach {clock.Elapsed.TotalSeconds:0.0} s – " +
                        (ex is LlmException le ? $"Status {le.Status}: " : ex.GetType().Name + ": ") + ex.Message.ReplaceLineEndings(" "));
            throw;
        }
    }

    private async Task<ResponseResult> StreamCoreAsync(JsonObject request, Action<string> onText, Action<string> onThinking, CancellationToken ct,
                                                       Action<PromptProgress>? onProgress)
    {
        request["stream"] = true;
        request["stream_options"] = new JsonObject { ["include_usage"] = true };
        string modelId = request["model"]?.GetValue<string>() ?? "";
        var external = Providers.Resolve(modelId);
        if (Providers.IsExternal(modelId) && external == null)
            throw new LlmException(404, Lang.T("llm.providerOff"));
        HttpRequestMessage req;
        if (external is (Provider provider, string providerModel))
        {
            request["model"] = providerModel;
            req = Providers.Request(HttpMethod.Post, provider.Url.TrimEnd('/') + "/chat/completions", provider);
        }
        else
        {
            // llama.cpp und Strata melden dann beim Lesen des Prompts prompt_progress im Stream (externe Anbieter könnten das Feld ablehnen)
            if (onProgress != null) request["return_progress"] = true;
            req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/chat/completions");
        }
        req.Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        HttpResponseMessage response;
        try { response = await (external != null ? externalHttp : http).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException ex) when (external != null)
        {
            throw new LlmException(0, Lang.T("llm.unreachable", external.Value.Provider.Name, ex.Message));
        }
        finally { req.Dispose(); }
        using HttpResponseMessage r = response;
        if (!r.IsSuccessStatusCode)
        {
            string error = await r.Content.ReadAsStringAsync(ct);
            if (external != null && (int)r.StatusCode == 401)
                throw new LlmException(401, Lang.T("llm.providerBadKey", external.Value.Provider.Name));
            throw new LlmException((int)r.StatusCode, (external != null ? external.Value.Provider.Name + ": " : "") + Truncate(error));
        }
        var result = new ResponseResult();
        var calls = new SortedDictionary<int, (StringBuilder Id, StringBuilder Name, StringBuilder Args)>();
        double? firstToken = null;
        using var reader = new StreamReader(await r.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is string line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") break;
            JsonNode? j;
            try { j = JsonNode.Parse(data); } catch { continue; }
            if (j?["error"] is JsonNode err) throw new LlmException(500, err["message"]?.ToString() ?? err.ToJsonString());
            // Prompt-Fortschritt (llama.cpp-Format, Strata gleich): processed zählt ab Token 0, cache = wiederverwendeter Anfang
            if (onProgress != null && j?["prompt_progress"] is JsonNode pp && Number(pp["total"]) is double total && total > 0)
                onProgress(new PromptProgress((int)total, (int)(Number(pp["cache"]) ?? 0), (int)(Number(pp["processed"]) ?? 0),
                                              (int)(Number(pp["time_ms"]) ?? 0)));

            if (j?["choices"]?.AsArray() is JsonArray choices && choices.Count > 0)
            {
                JsonNode? delta = choices[0]?["delta"];
                if (delta?["reasoning_content"]?.GetValue<string>() is string rc && rc.Length > 0) { result.Thinking.Append(rc); onThinking(rc); }
                if (delta?["content"]?.GetValue<string>() is string c && c.Length > 0)
                {
                    firstToken ??= clock.Elapsed.TotalSeconds;
                    result.Text.Append(c);
                    onText(c);
                }
                foreach (JsonNode? tc in delta?["tool_calls"]?.AsArray() ?? new JsonArray())
                {
                    int i = tc?["index"]?.GetValue<int>() ?? 0;
                    if (!calls.TryGetValue(i, out var a)) calls[i] = a = (new StringBuilder(), new StringBuilder(), new StringBuilder());
                    if (tc?["id"]?.GetValue<string>() is string id) a.Id.Append(id);
                    if (tc?["function"]?["name"]?.GetValue<string>() is string n) a.Name.Append(n);
                    if (tc?["function"]?["arguments"]?.GetValue<string>() is string ar) a.Args.Append(ar);
                }
                if (choices[0]?["finish_reason"]?.GetValue<string>() is string fr) result.FinishReason = fr;
            }
            // Messwerte: llama.cpp/Strata liefern "timings", OpenAI-Stil "usage"
            if (j?["timings"] is JsonNode t)
            {
                result.Stats.TokPerSec = Number(t["predicted_per_second"]) ?? result.Stats.TokPerSec;
                result.Stats.PromptTokPerSec = Number(t["prompt_per_second"]) ?? result.Stats.PromptTokPerSec;
            }
            if (j?["usage"] is JsonNode u)
            {
                result.Stats.TokensOut = (int?)Number(u["completion_tokens"]) ?? result.Stats.TokensOut;
                result.Stats.TokensIn = (int?)Number(u["prompt_tokens"]) ?? result.Stats.TokensIn;
            }
            if (j?["model"]?.GetValue<string>() is string model) result.Stats.Model = model;
        }
        result.Stats.Seconds = clock.Elapsed.TotalSeconds;
        if (result.Stats.TokPerSec == null && result.Stats.TokensOut is int tokensOut && firstToken is double t0 && result.Stats.Seconds > t0)
            result.Stats.TokPerSec = tokensOut / (result.Stats.Seconds - t0);
        foreach (var (i, a) in calls)
            result.ToolCalls.Add(new ToolCall
            {
                Id = a.Id.Length > 0 ? a.Id.ToString() : "call_" + i + "_" + Guid.NewGuid().ToString("N")[..8],
                Name = a.Name.ToString(),
                Arguments = a.Args.Length > 0 ? a.Args.ToString() : "{}",
            });
        return result;
    }

    /// <summary>
    /// Chat-Anfrage ohne Protokoll-Eintrag: für die Vervollständigung im Editor, die bei jeder Tipp-Pause läuft.
    /// Fehler kommen als LlmException wie bei <see cref="StreamAsync"/>.
    /// </summary>
    public Task<ResponseResult> QuietAsync(JsonObject request, CancellationToken ct) => StreamCoreAsync(request, _ => { }, _ => { }, ct, null);

    /// <summary>
    /// Fill-in-the-Middle über llama-swap (/infill von llama.cpp; llama-swap wählt das Modell über „model“).
    /// Ergebnis: der eingefügte Text. Fehler: LlmException mit Status (501 = Modell ohne FIM-Token, 404 = kein llama.cpp).
    /// </summary>
    public async Task<string> InfillAsync(JsonObject request, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/infill")
        {
            Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage r = await http.SendAsync(req, ct);
        string body = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new LlmException((int)r.StatusCode, Truncate(body));
        return JsonNode.Parse(body)?["content"]?.GetValue<string>() ?? "";
    }

    private static double? Number(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? d : null;
    private static string Truncate(string s) => s.Length > 600 ? s[..600] + " …" : s;
}

internal sealed class LlmException : Exception
{
    public int Status { get; }
    public LlmException(int status, string text) : base(text) => Status = status;
}

/// <summary>Fortschritt beim Lesen des Prompts: Token gesamt, davon aus dem Cache, bisher gelesen (ab 0), Zeit seit Beginn.</summary>
internal sealed record PromptProgress(int Total, int Cache, int Processed, int TimeMs);
