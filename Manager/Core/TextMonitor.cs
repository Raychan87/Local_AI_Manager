using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Laufende Textanfrage. Phase: "Prompt" (liest die Eingabe) oder "Antwort" (schreibt).</summary>
internal sealed record TextLive(
    string Model, string Phase,
    int? PromptRead, int? PromptTotal, int Reused, double? PromptTokS,
    int Generated, double? TokS, double? TokSAverage, double? Seconds, int QueueCount);

/// <summary>Abgeschlossene Textanfrage.</summary>
internal sealed record TextLast(
    string Model, int PromptTokens, int PromptRead, int Reused, double? PromptTokS, double? PromptSec,
    int Output, double? TokS, double? ResponseSec, DateTime End);

/// <summary>
/// Fragt die geladenen Textmodelle direkt an ihrem eigenen Port ab (nicht über llama-swap, damit die TTL nicht verlängert wird).
/// Strata: GET /metrics (JSON mit "live" und "requests"). llama.cpp: GET /slots (erzeugte Token je Slot, daraus Token/s).
/// </summary>
internal sealed class TextMonitor : IDisposable
{
    private readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
    private readonly Dictionary<string, (int N, DateTime ToTime, DateTime Start, double? TokS)> slotState = new();
    private readonly HashSet<string> withoutSlots = new();

    public async Task<(TextLive? Live, TextLast? Last)> QueryAsync(IEnumerable<RunningModel> models2)
    {
        TextLive? live = null;
        TextLast? latest = null;
        foreach (RunningModel m in models2)
        {
            if (m.Id == "comfyui_auto" || !m.Ready || Address(m) is not string url) continue;
            try
            {
                TextLive? l;
                TextLast? e = null;
                if (IsStrata(m)) (l, e) = await StrataAsync(m, url);
                else l = await SlotsAsync(m, url);
                if (l != null && live == null) live = l;
                if (e != null && (latest == null || e.End > latest.End)) latest = e;
            }
            catch { /* Modell antwortet gerade nicht - beim nächsten Takt wieder */ }
        }
        return (live, latest);
    }

    private static bool IsStrata(RunningModel m) =>
        (m.Cmd ?? "").Contains("strata", StringComparison.OrdinalIgnoreCase);

    /// <summary>Eigener Port des Modells (aus /running, sonst aus der Startzeile).</summary>
    public static string? Address(RunningModel m)
    {
        if (!string.IsNullOrEmpty(m.Proxy) && m.Proxy.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !m.Proxy.Contains("${"))
            return m.Proxy.TrimEnd('/');
        if (m.Cmd != null)
        {
            Match t = Regex.Match(m.Cmd, @"--?port\s+(\d+)", RegexOptions.IgnoreCase);
            if (t.Success) return "http://127.0.0.1:" + t.Groups[1].Value;
        }
        return null;
    }

    // ------------------------------------------------------------------ Strata

    private async Task<(TextLive?, TextLast?)> StrataAsync(RunningModel m, string url)
    {
        string text = await http.GetStringAsync(url + "/metrics");
        using JsonDocument doc = JsonDocument.Parse(text);
        JsonElement root = doc.RootElement;

        TextLive? live = null;
        if (Json.Field(root, "live") is JsonElement l)
        {
            string state = Json.Text(l, "state") ?? "idle";
            int generated = (int)(Json.Number(l, "generated") ?? 0);
            bool working = generated > 0 || Json.Number(l, "prompt_total") != null || Json.Number(l, "prompt_tokens") != null
                            || (Json.Number(l, "queued") ?? 0) > 0;
            if (state != "idle" && working)
            {
                string phase = Json.Text(l, "phase") ?? "";
                bool writes = generated > 0 || phase.Contains("decod", StringComparison.OrdinalIgnoreCase)
                                || phase.Contains("answer", StringComparison.OrdinalIgnoreCase);
                int? total = Whole(Json.Number(l, "prompt_total") ?? Json.Number(l, "prompt_tokens"));
                int? readBytes = Whole(Json.Number(l, "prompt_read"));
                double? sec = Json.Number(l, "elapsed_s");
                double? tokSAverage = Positive(Json.Number(l, "tok_s_mean"));
                // prefill_tok_s_mean ist bei manchen Engines ein Mittel über mehrere Anfragen -> selbst rechnen:
                // beim Lesen gelesene Token / Laufzeit, beim Schreiben Prompt / (Laufzeit - Schreibzeit)
                double? promptTokS = null;
                if (!writes && readBytes is int gl && gl > 0 && sec is double s1 && s1 > 0.3) promptTokS = gl / s1;
                else if (writes && total is int gs && gs > 0 && sec is double s2 && tokSAverage is double tm)
                {
                    double reading = s2 - generated / tm;
                    if (reading > 0.3) promptTokS = gs / reading;
                }
                live = new TextLive(
                    m.DisplayName, writes ? Lang.T("status.answer") : "Prompt",
                    readBytes, total, (int)(Json.Number(l, "reused") ?? 0), promptTokS,
                    generated, Positive(Json.Number(l, "tok_s")), tokSAverage, sec, (int)(Json.Number(l, "queued") ?? 0));
            }
        }

        TextLast? latest = null;
        if (Json.Field(root, "requests") is JsonElement reqs && reqs.ValueKind == JsonValueKind.Array)
        {
            JsonElement? updated = null;
            double best = double.MinValue;
            foreach (JsonElement r in reqs.EnumerateArray())
                if ((Json.Number(r, "time") ?? 0) is double t && t > best) { best = t; updated = r; }
            if (updated is JsonElement e)
            {
                int prompt = (int)(Json.Number(e, "prompt_tokens") ?? Json.Number(e, "prompt_total") ?? 0);
                int readBytes = (int)(Json.Number(e, "prompt_read") ?? prompt);
                int output = (int)(Json.Number(e, "output_tokens") ?? 0);
                double? promptMs = Positive(Json.Number(e, "prompt_ms"));
                double? decodeMs = Positive(Json.Number(e, "decode_ms"));
                double? tokS = Positive(Json.Number(e, "decode_tok_s"))
                               ?? (decodeMs is double d && output > 1 ? output / (d / 1000) : (double?)null);
                double start = Json.Number(e, "time") ?? 0;
                double end = start + (Json.Number(e, "duration_s") ?? 0);
                latest = new TextLast(
                    m.DisplayName, prompt, readBytes, (int)(Json.Number(e, "reused") ?? 0),
                    promptMs is double p && readBytes > 0 ? readBytes / (p / 1000) : (double?)null, promptMs / 1000,
                    output, tokS, decodeMs / 1000,
                    DateTimeOffset.FromUnixTimeMilliseconds((long)(end * 1000)).LocalDateTime);
            }
        }
        return (live, latest);
    }

    // ------------------------------------------------------------------ llama.cpp

    private async Task<TextLive?> SlotsAsync(RunningModel m, string url)
    {
        if (withoutSlots.Contains(m.Id)) return null;
        using HttpResponseMessage response = await http.GetAsync(url + "/slots");
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode is 404 or 501) withoutSlots.Add(m.Id);   // mit --no-slots gestartet
            return null;
        }
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        bool active = false;
        int generated = 0, prompt = 0;
        foreach (JsonElement s in doc.RootElement.EnumerateArray())
        {
            if (Json.Text(s, "is_processing") != "true") continue;
            active = true;
            JsonElement? nt = Json.Field(s, "next_token");
            if (nt is JsonElement n && n.ValueKind == JsonValueKind.Array && n.GetArrayLength() > 0) nt = n[0];
            generated += (int)((nt is JsonElement x ? Json.Number(x, "n_decoded") : null) ?? Json.Number(s, "n_decoded") ?? 0);
            prompt += (int)(Json.Number(s, "n_prompt_tokens") ?? 0);
        }

        DateTime now = DateTime.Now;
        if (!active) { slotState.Remove(m.Id); return null; }

        double? tokS = null;
        DateTime start = now;
        if (slotState.TryGetValue(m.Id, out var old) && generated >= old.N)
        {
            start = old.Start;
            double sec = (now - old.ToTime).TotalSeconds;
            tokS = generated > old.N && sec > 0.2 ? (generated - old.N) / sec : old.TokS;
        }
        slotState[m.Id] = (generated, now, start, tokS);
        return new TextLive(m.DisplayName, generated > 0 ? Lang.T("status.answer") : "Prompt",
            null, prompt > 0 ? prompt : null, 0, null, generated, tokS, null, (now - start).TotalSeconds, 0);
    }

    private static int? Whole(double? d) => d is double x ? (int)x : null;
    private static double? Positive(double? d) => d is double x && x > 0 && double.IsFinite(x) ? x : null;

    public void Dispose() => http.Dispose();
}
