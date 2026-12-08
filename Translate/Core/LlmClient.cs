using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Local_AI_Translate;

/// <summary>
/// Modell aus llama-swap (Vision aus metadata „vision: true“ in config.yaml) oder von einem externen Anbieter
/// (ID „@anbieter/modell“, Name „Anbieter · Modell“, Bildfähigkeit und Kontext erkannt bzw. von Hand gesetzt).
/// </summary>
internal sealed record ModelInfo(string Id, string Name, bool Vision = false, int? Context = null, string? Provider = null)
{
    public bool External => Provider != null;
    public override string ToString() => Context is int c ? $"{Name}  ({Providers.ShortContext(c)})" : Name;
}

internal sealed record RunningModel(string Id, string State);

/// <summary>
/// OpenAI-kompatible API von llama-swap (Port 9292) – auch übers Netz (Notebook). Anfragen an Modelle externer Anbieter
/// („@anbieter/modell“) gehen an deren Adresse mit deren Key.
/// </summary>
internal sealed class LlmClient : IDisposable
{
    private readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    /// <summary>Für externe Anbieter: ohne Standard-Header, damit der Key von llama-swap nie an einen fremden Dienst geht.</summary>
    private readonly HttpClient externalHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private Func<string> baseAddress = () => "";
    private string baseUrl => baseAddress().TrimEnd('/');

    /// <param name="baseAddress">Adresse von llama-swap; wird bei jeder Anfrage gelesen (Ports können sich im Manager ändern).</param>
    public void Configure(Func<string> baseAddress, string key)
    {
        this.baseAddress = baseAddress;
        http.DefaultRequestHeaders.Authorization = key.Length > 0 ? new AuthenticationHeaderValue("Bearer", key) : null;
    }

    public void Dispose()
    {
        http.Dispose();
        externalHttp.Dispose();
    }

    public async Task<List<ModelInfo>> ModelsAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(8000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/v1/models", cts.Token);
        if ((int)r.StatusCode == 401) throw new LlmException(401, "API-Key falsch oder fehlt (Einstellungen).");
        r.EnsureSuccessStatusCode();
        JsonNode? j = JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        var list = new List<ModelInfo>();
        foreach (JsonNode? m in j?["data"]?.AsArray() ?? new JsonArray())
        {
            string? id = m?["id"]?.GetValue<string>();
            if (id == null || id == "comfyui_auto") continue;   // ComfyUI ist kein Textmodell
            string name = m!["name"]?.GetValue<string>() is string n && n.Length > 0 ? n : id;
            // metadata aus config.yaml: llama-swap liefert sie unter meta.llamaswap (ältere Versionen direkt unter meta)
            JsonNode? meta = m["meta"];
            bool vision = (meta?["llamaswap"]?["vision"] ?? meta?["vision"]) is JsonValue v && v.TryGetValue(out bool b) && b;
            list.Add(new ModelInfo(id, name, vision));
        }
        return list.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<List<RunningModel>> RunningAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(4000);
        JsonNode? j = JsonNode.Parse(await http.GetStringAsync(baseUrl + "/running", cts.Token));
        return (j?["running"]?.AsArray() ?? new JsonArray())
            .Select(m => new RunningModel(m?["model"]?.GetValue<string>() ?? "?", m?["state"]?.GetValue<string>() ?? "?")).ToList();
    }

    /// <summary>
    /// Gestreamte Antwort; onText bekommt die Teilstücke. Liefert Token/s, falls der Server sie meldet.
    /// raw = true: /v1/completions mit fertigem Prompt (request["prompt"]) statt /v1/chat/completions.
    /// </summary>
    public async Task<double?> StreamAsync(JsonObject request, Action<string> onText, CancellationToken ct, bool raw = false)
    {
        // Eckdaten (Modell, Dauer, Länge der Antwort, Ergebnis) ins Protokoll – der Text nie
        string modelId = request["model"]?.GetValue<string>() ?? "?";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int chars = 0;
        try
        {
            double? tokS = await StreamCoreAsync(request, t => { chars += t.Length; onText(t); }, ct, raw);
            AppLog.Info($"Anfrage {modelId}: ok, {clock.Elapsed.TotalSeconds:0.0} s, {chars} Zeichen" + (tokS is double v ? $", {v:0.0} t/s" : ""));
            return tokS;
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

    private async Task<double?> StreamCoreAsync(JsonObject request, Action<string> onText, CancellationToken ct, bool raw)
    {
        request["stream"] = true;
        string path = raw ? "/completions" : "/chat/completions";
        var external = Providers.Resolve(request["model"]?.GetValue<string>() ?? "");
        if (Providers.IsExternal(request["model"]?.GetValue<string>() ?? "") && external == null)
            throw new LlmException(404, "Anbieter des Modells ist ausgeschaltet oder gelöscht (Einstellungen → Anbieter).");
        HttpRequestMessage req;
        if (external is (Provider provider, string model))
        {
            request["model"] = model;
            request.Remove("chat_template_kwargs");   // nur llama.cpp; OpenAI & Co. lehnen unbekannte Felder ab
            req = Providers.Request(HttpMethod.Post, provider.Url.TrimEnd('/') + path, provider);
        }
        else req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1" + path);
        req.Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage r;
        try { r = await (external != null ? externalHttp : http).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException ex) when (external != null)
        {
            throw new LlmException(0, $"{external.Value.Provider.Name} nicht erreichbar ({ex.Message}).");
        }
        finally { req.Dispose(); }
        using HttpResponseMessage response = r;
        if (!r.IsSuccessStatusCode)
        {
            string error = await r.Content.ReadAsStringAsync(ct);
            if ((int)r.StatusCode == 401)
                error = external != null ? $"API-Key von {external.Value.Provider.Name} falsch oder fehlt (Einstellungen → Anbieter)."
                                         : "API-Key falsch oder fehlt (Einstellungen).";
            throw new LlmException((int)r.StatusCode, error.Length > 400 ? error[..400] + " …" : error);
        }
        double? tokS = null;
        using var reader = new StreamReader(await r.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is string line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") break;
            JsonNode? j;
            try { j = JsonNode.Parse(data); } catch { continue; }
            if (j?["error"] is JsonNode err) throw new LlmException(500, err["message"]?.ToString() ?? err.ToJsonString());
            if (j?["choices"]?.AsArray() is JsonArray choices && choices.Count > 0
                && (raw ? choices[0]?["text"] : choices[0]?["delta"]?["content"])?.GetValue<string>() is string c && c.Length > 0)
                onText(c);
            if (j?["timings"]?["predicted_per_second"] is JsonValue v && v.TryGetValue(out double d)) tokS = d;
        }
        return tokS;
    }
}

internal sealed class LlmException : Exception
{
    public int Status { get; }
    public LlmException(int status, string text) : base(text) => Status = status;
}
