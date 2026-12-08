using System.Globalization;
using System.Text.Json.Nodes;

namespace Local_AI_Manager;

/// <summary>
/// Empfohlene Sampling-Werte des Herstellers – nur als Vorschlag für „Herstellerwerte übernehmen“, nie fest eingebaut.
/// Quellen: GGUF-Kopf (general.sampling.*), generation_config.json im EXL3-Ordner oder auf Hugging Face (Repo, sonst Basismodell).
/// Ergebnis in den Namen der API (temperature, top_p, top_k, min_p, presence_penalty, repeat_penalty).
/// </summary>
internal static class SamplingDefaults
{
    /// <summary>GGUF-Schlüssel nach „general.sampling.“ → Name in der API; null = nicht übernehmen.</summary>
    public static string? ApiName(string ggufKey) => ggufKey switch
    {
        "temp" or "temperature" => "temperature",
        "top_p" => "top_p",
        "top_k" => "top_k",
        "min_p" => "min_p",
        "penalty_repeat" or "repeat_penalty" => "repeat_penalty",
        "penalty_present" or "presence_penalty" => "presence_penalty",
        _ => null,
    };

    /// <summary>Wert als Text (Zahlen mit Punkt, höchstens 4 Nachkommastellen); null = kein einfacher Wert.</summary>
    public static string? Text(object? v) => v switch
    {
        float f => Number(f),
        double d => Number(d),
        int or uint or long or ulong or short or ushort or byte or sbyte => Convert.ToString(v, CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        string s when s.Length > 0 => s,
        _ => null,
    };

    private static string Number(double d) => Math.Round(d, 4).ToString("0.0###", CultureInfo.InvariantCulture);

    /// <summary>generation_config.json auswerten.</summary>
    public static Dictionary<string, string> FromJson(string json)
    {
        var r = new Dictionary<string, string>();
        if (JsonNode.Parse(json) is not JsonObject o) return r;
        void Take(string jsonKey, string api)
        {
            if (o[jsonKey] is JsonValue v && v.TryGetValue(out double d)) r[api] = jsonKey == "top_k" ? ((long)d).ToString(CultureInfo.InvariantCulture) : Number(d);
        }
        Take("temperature", "temperature");
        Take("top_p", "top_p");
        Take("top_k", "top_k");
        Take("min_p", "min_p");
        Take("presence_penalty", "presence_penalty");
        Take("repetition_penalty", "repeat_penalty");
        // do_sample = false heißt: greedy – dann sind die übrigen Werte nur Platzhalter
        if (o["do_sample"] is JsonValue ds && ds.TryGetValue(out bool sample) && !sample) r.Clear();
        return r;
    }

    /// <summary>generation_config.json in einem lokalen Ordner (EXL3).</summary>
    public static Dictionary<string, string> FromFolder(string folder)
    {
        string f = Path.Combine(folder, "generation_config.json");
        try { return File.Exists(f) ? FromJson(File.ReadAllText(f)) : new(); }
        catch { return new(); }
    }

    /// <summary>generation_config.json von Hugging Face: erst das Repo selbst, dann sein Basismodell. Leer = nichts gefunden.</summary>
    public static async Task<(Dictionary<string, string> Values, string? Source)> FromHfAsync(string repo, CancellationToken ct)
    {
        foreach (string? r in new[] { repo, null })
        {
            string? name = r;
            if (name == null)
            {
                try { name = (await HuggingFace.InfoAsync(repo, ct)).Base; } catch (Exception ex) when (ex is not OperationCanceledException) { name = null; }
                if (name == null || name == repo) break;
            }
            try
            {
                using HttpResponseMessage resp = await LlamaModels.Http.GetAsync($"https://huggingface.co/{name}/resolve/main/generation_config.json", ct);
                if (!resp.IsSuccessStatusCode) continue;
                Dictionary<string, string> v = FromJson(await resp.Content.ReadAsStringAsync(ct));
                if (v.Count > 0) return (v, name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return (new(), null);
    }
}
