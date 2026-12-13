using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Local_AI_Chat;

// Gleicher Inhalt in Chat/Core/Providers.cs und Translate/Core/Providers.cs (nur der Namensraum unterscheidet sich):
// beide Programme lesen und schreiben dieselbe Datei providers.json. Änderungen bitte in beiden Dateien machen.

/// <summary>
/// Ein Modell in der Liste des Nutzers (<see cref="Provider.Models"/>): ob es in der Auswahl steht und von Hand gesetzte
/// Werte (null = wie erkannt). Modelle ohne Eintrag sind neu beim Anbieter und stehen nicht in der Auswahl, bis der
/// Nutzer sie im Dialog anhakt; Modelle, die der Anbieter nicht mehr meldet, fallen beim Abruf aus der Liste.
/// </summary>
internal sealed class ModelSetting
{
    /// <summary>In der Modellauswahl zeigen (vom Dialog immer gesetzt).</summary>
    public bool? Show { get; set; }
    /// <summary>Versteht Bilder; null = wie erkannt.</summary>
    public bool? Vision { get; set; }
    /// <summary>Versteht Videos; null = wie erkannt.</summary>
    public bool? Video { get; set; }
    /// <summary>Kontextgröße in Token; null = wie erkannt.</summary>
    public int? Context { get; set; }

    [JsonIgnore] public bool IsEmpty => Show == null && Vision == null && Video == null && Context == null;
}

/// <summary>Ein Modell aus dem letzten Abruf, samt Erkennung.</summary>
internal sealed class CachedModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool? Vision { get; set; }
    public string VisionSource { get; set; } = "";
    public bool? Video { get; set; }
    public string VideoSource { get; set; } = "";
    public int? Context { get; set; }
    public string ContextSource { get; set; } = "";
    public string? Type { get; set; }
}

/// <summary>
/// Letzter erfolgreicher Abruf eines Anbieters: Adresse, welche Zusatzabfrage der Server kennt (dann wird nur diese
/// gestellt), Zeitpunkt und Modelle. Ist der Anbieter gestört (z. B. 429), bleiben diese Modelle in der Auswahl.
/// </summary>
internal sealed class ProviderCache
{
    public string Url { get; set; } = "";
    /// <summary>"litellm", "lmstudio", "llamacpp", "ollama" oder "none"; null = noch nicht ermittelt.</summary>
    public string? Server { get; set; }
    public DateTime Fetched { get; set; }
    public List<CachedModel> Models { get; set; } = new();
}

/// <summary>Externer Anbieter mit OpenAI-kompatibler Schnittstelle (z. B. Blablador, OpenRouter, Ollama, LM Studio).</summary>
internal sealed class Provider
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    /// <summary>Adresse der Schnittstelle, z. B. https://api.example.org/v1 (nach dem ersten Abruf mit „/v1“, falls nötig).</summary>
    public string Url { get; set; } = "";
    public string? EncryptedKey { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Von Hand gesetzte Werte je Modell-ID.</summary>
    public Dictionary<string, ModelSetting> Models { get; set; } = new();
    /// <summary>Letzter erfolgreicher Abruf (für Störungen beim Anbieter und um Anfragen zu sparen).</summary>
    public ProviderCache? Cache { get; set; }

    /// <summary>API-Key im Klartext (gespeichert über den Schutz des Programms, wie der Key von llama-swap).</summary>
    [JsonIgnore]
    public string Key
    {
        get
        {
            if (EncryptedKey == null || Settings.KeyProtector == null) return "";
            try { return Settings.KeyProtector.Unprotect(EncryptedKey); }
            catch { return ""; }
        }
        set => EncryptedKey = string.IsNullOrWhiteSpace(value) ? null
            : (Settings.KeyProtector ?? throw new InvalidOperationException("Settings.KeyProtector fehlt")).Protect(value.Trim());
    }

    public ModelSetting? SettingFor(string model) => Models.TryGetValue(model, out ModelSetting? s) ? s : null;

    public Provider Copy() => JsonSerializer.Deserialize<Provider>(JsonSerializer.Serialize(this))!;
}

/// <summary>
/// Liste der externen Anbieter, gemeinsam für Local AI Chat und Local AI Translate: Windows
/// %APPDATA%\Local_AI\Config\providers.json, Linux ~/.config/Local_AI/Config/providers.json (nur für den eigenen Benutzer lesbar).
/// </summary>
internal sealed class ProviderStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public List<Provider> Providers { get; set; } = new();

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", "Config", "providers.json");

    /// <summary>Zuletzt gelesener Stand (für das Weiterleiten der Anfragen).</summary>
    public static ProviderStore Current { get; private set; } = new();

    public static ProviderStore Load()
    {
        ProviderStore store;
        try
        {
            store = File.Exists(FilePath) ? JsonSerializer.Deserialize<ProviderStore>(File.ReadAllText(FilePath), Options) ?? new() : new();
        }
        catch { store = new(); }
        Current = store;
        return store;
    }

    public void Save()
    {
        foreach (Provider p in Providers)
            foreach (string id in p.Models.Where(m => m.Value.IsEmpty).Select(m => m.Key).ToList()) p.Models.Remove(id);
        string folder = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(folder);
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
        if (!OperatingSystem.IsWindows())
        {
            // Linux: Ordner und Datei nur für den eigenen Benutzer (die API-Keys stehen darin)
            try
            {
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }
        }
        File.Move(temp, FilePath, overwrite: true);
        Current = this;
    }

    public Provider? Find(string id) => Providers.FirstOrDefault(p => p.Id == id);
}

/// <summary>Ein Modell eines Anbieters, wie die Schnittstelle es meldet, samt erkannter Fähigkeiten.</summary>
internal sealed record ProviderModel(Provider Provider, string Id, string Name, bool? DetectedVision, string VisionSource,
                                     int? DetectedContext, string ContextSource, bool LikelyChat,
                                     bool? DetectedVideo = null, string VideoSource = "")
{
    public ModelSetting? Setting => Provider.SettingFor(Id);
    /// <summary>In der Auswahl nur, was der Nutzer angehakt hat.</summary>
    public bool Show => Setting?.Show ?? false;
    /// <summary>Neu beim Anbieter: noch nicht in der Liste des Nutzers.</summary>
    public bool IsNew => Setting == null;
    /// <summary>Video setzt Bildverständnis voraus.</summary>
    public bool Vision => Setting?.Vision ?? DetectedVision ?? Video;
    /// <summary>Nur, wenn der Anbieter es meldet oder der Nutzer es einschaltet – sonst bekommt das Modell 12 Einzelbilder.</summary>
    public bool Video => Setting?.Video ?? DetectedVideo ?? false;
    public int? Context => Setting?.Context ?? DetectedContext;
    public string QualifiedId => Providers.Qualify(Provider.Id, Id);
    public string DisplayName => $"{Provider.Name} · {Name}";
}

/// <summary>
/// Was beim Abruf der Modelle eines Anbieters herauskam. Bei einem Fehler mit gespeichertem letzten Stand: Error gesetzt,
/// Models aus dem letzten Abruf, CachedFrom = dessen Zeitpunkt.
/// </summary>
internal sealed record ProviderResult(Provider Provider, List<ProviderModel> Models, string? Error, DateTime? CachedFrom = null);

/// <summary>
/// Externe Anbieter: Modelle abrufen und Fähigkeiten erkennen. Erkannt wird, was die Schnittstelle verrät – zuerst aus
/// der Modellliste (Felder verschiedener Anbieter: context_length, max_model_len, architecture.input_modalities,
/// capabilities …), sonst über die Zusatzabfragen bekannter Server (LiteLLM /model/info, LM Studio /api/v0/models,
/// Ollama /api/show, llama.cpp /props), zuletzt am Namen des Modells (z. B. „vl“, „vision“, „128k“) – das gilt dann
/// als „vermutet“. Von Hand gesetzte Werte (<see cref="ModelSetting"/>) gehen immer vor.
/// Modell-IDs externer Modelle tragen den Anbieter vorn: „@anbieter/modell“; IDs ohne „@“ sind llama-swap.
/// </summary>
internal static class Providers
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static string Qualify(string providerId, string model) => "@" + providerId + "/" + model;

    /// <summary>„@anbieter/modell“ zerlegen; false = Modell von llama-swap.</summary>
    public static bool TryParse(string id, out string providerId, out string model)
    {
        providerId = model = "";
        if (!id.StartsWith('@')) return false;
        int slash = id.IndexOf('/');
        if (slash < 2) return false;
        providerId = id[1..slash];
        model = id[(slash + 1)..];
        return model.Length > 0;
    }

    public static bool IsExternal(string id) => TryParse(id, out _, out _);

    /// <summary>Anbieter und Modell-ID beim Anbieter für eine Modell-ID; null = llama-swap oder Anbieter unbekannt/aus.</summary>
    public static (Provider Provider, string Model)? Resolve(string id) =>
        TryParse(id, out string pid, out string model) && ProviderStore.Current.Find(pid) is { Enabled: true } p ? (p, model) : null;

    /// <summary>Anfrage mit dem Key des Anbieters.</summary>
    public static HttpRequestMessage Request(HttpMethod method, string url, Provider p, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        string key = p.Key;
        if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    /// <summary>Server-Adresse ohne „/v1“ am Ende (für die Zusatzabfragen von Ollama, LM Studio, llama.cpp, LiteLLM).</summary>
    private static string ServerRoot(string apiRoot) => Regex.Replace(apiRoot.TrimEnd('/'), @"/v1$", "");

    /// <summary>
    /// Alle aktiven Anbieter abrufen (gleichzeitig). Modelle, die ein Anbieter nicht mehr meldet, fallen aus der Liste des
    /// Nutzers; das und eine um „/v1“ ergänzte Adresse wird gespeichert.
    /// </summary>
    /// <summary>So lange gilt ein Abruf beim Öffnen der Einstellungen oder des Dialogs als aktuell (spart Anfragen).</summary>
    public static readonly TimeSpan RecentAge = TimeSpan.FromMinutes(10);

    /// <param name="maxAge">Ist der letzte Abruf jünger, wird er genommen statt neu abzurufen; null = immer neu.</param>
    public static async Task<List<ProviderResult>> LoadAllAsync(ProviderStore store, TimeSpan? maxAge = null, CancellationToken ct = default)
    {
        List<string> urls = store.Providers.Select(p => p.Url).ToList();
        List<DateTime?> fetched = store.Providers.Select(p => p.Cache?.Fetched).ToList();
        List<ProviderResult> results = (await Task.WhenAll(store.Providers.Where(p => p.Enabled).Select(p => DetectAsync(p, maxAge, ct)))).ToList();
        bool changed = !store.Providers.Select(p => p.Url).SequenceEqual(urls) || !store.Providers.Select(p => p.Cache?.Fetched).SequenceEqual(fetched);
        foreach (ProviderResult r in results) changed |= Prune(r);
        if (changed)
        {
            try { store.Save(); }
            catch { }
        }
        return results;
    }

    /// <summary>
    /// Einträge für Modelle entfernen, die der Anbieter nicht mehr meldet. Nur nach einem erfolgreichen Abruf mit Modellen
    /// (bei einer Störung bleibt die Liste, wie sie ist). true = etwas entfernt.
    /// </summary>
    public static bool Prune(ProviderResult r)
    {
        if (r.Error != null || r.Models.Count == 0) return false;
        var ids = r.Models.Select(m => m.Id).ToHashSet();
        List<string> gone = r.Provider.Models.Keys.Where(id => !ids.Contains(id)).ToList();
        foreach (string id in gone) r.Provider.Models.Remove(id);
        return gone.Count > 0;
    }

    /// <summary>Stand eines Anbieters für die Liste in den Einstellungen.</summary>
    public static string StateText(Provider p, ProviderResult? r)
    {
        if (!p.Enabled) return Lang.T("provider.state.off");
        if (r == null) return Lang.T("provider.state.notFetched");
        if (r.Error != null && r.CachedFrom == null) return Lang.T("tool.error", r.Error);
        int added = r.Models.Count(m => m.IsNew);
        string state = Lang.T("provider.state.models", r.Models.Count(m => m.Show), r.Models.Count)
                       + (added == 1 ? Lang.T("provider.state.newOne") : added > 1 ? Lang.T("provider.state.new", added) : "");
        return r.CachedFrom is DateTime at ? Lang.T("provider.state.cached", r.Error, at.ToString(Lang.IsGerman ? "dd.MM. HH:mm" : "d MMM HH:mm"), state) : state;
    }

    /// <summary>
    /// Modelle eines Anbieters abrufen und erkennen. Antwortet die Adresse nicht mit einer Modellliste und fehlt „/v1“,
    /// wird es mit „/v1“ versucht; klappt das, steht danach die Adresse mit „/v1“ im Anbieter (<paramref name="p"/>.Url).
    /// </summary>
    /// <param name="maxAge">Ist der letzte Abruf (gleiche Adresse) jünger, wird er genommen; null = immer neu abrufen.</param>
    public static async Task<ProviderResult> DetectAsync(Provider p, TimeSpan? maxAge = null, CancellationToken ct = default)
    {
        string url = p.Url.Trim().TrimEnd('/');
        if (url.Length == 0) return new ProviderResult(p, new(), Lang.T("provider.noUrl"));
        if (!url.Contains("://")) url = "https://" + url;
        ProviderCache? cache = p.Cache is ProviderCache last && (last.Url == url || last.Url == url + "/v1") ? last : null;
        if (cache != null && maxAge is TimeSpan age && DateTime.Now - cache.Fetched < age) return FromCache(p, cache, null);
        ProviderResult Failed(string error) =>
            cache is { Models.Count: > 0 } ? FromCache(p, cache, error) : new ProviderResult(p, new(), error);
        JsonNode? list;
        try
        {
            (list, int status) = await GetJsonAsync(url + "/models", p, 15000, ct);
            if (list == null && !url.EndsWith("/v1", StringComparison.Ordinal))
            {
                (JsonNode? second, int status2) = await GetJsonAsync(url + "/v1/models", p, 15000, ct);
                if (second != null) { list = second; url += "/v1"; }
                else if (status == 0 || status == 404) status = status2;
            }
            if (list == null)
                return Failed(status switch
                {
                    401 or 403 => Lang.T("provider.badKey"),
                    404 => Lang.T("provider.noList"),
                    0 => Lang.T("provider.unreachable"),
                    _ => Lang.T("provider.fetchError", status),
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppLog.Error(ex); return Failed("Nicht erreichbar: " + ex.Message); }
        p.Url = url;

        var found = new List<Found>();
        JsonArray items = list["data"] as JsonArray ?? list["models"] as JsonArray ?? list as JsonArray ?? new JsonArray();
        foreach (JsonNode? m in items)
        {
            string? id = Text(m?["id"]) ?? Text(m?["name"]) ?? Text(m?["model"]);
            if (id == null) continue;
            string? name = Text(m!["display_name"]) ?? Text(m["name"]);
            var f = new Found(id) { Name = name != null && name.Length < 80 ? name : id };
            ReadFields(m, f, Lang.T("provider.source.list"));
            found.Add(f);
        }

        // Zusatzabfragen bekannter Server, wenn noch etwas fehlt. Ist bekannt, welche der Server kennt, nur diese.
        string root = ServerRoot(url);
        string? server = cache?.Server;
        if (found.Any(f => f.Vision == null || f.Context == null) && server != "none")
        {
            if (server == null)
            {
                bool[] answered = await Task.WhenAll(LiteLlmAsync(root, url, p, found, ct), LmStudioAsync(root, p, found, ct), LlamaCppAsync(root, p, found, ct));
                server = answered[0] ? "litellm" : answered[1] ? "lmstudio" : answered[2] ? "llamacpp"
                       : await OllamaAsync(root, p, found, ct) ? "ollama" : "none";
            }
            else
                _ = server switch
                {
                    "litellm" => await LiteLlmAsync(root, url, p, found, ct),
                    "lmstudio" => await LmStudioAsync(root, p, found, ct),
                    "llamacpp" => await LlamaCppAsync(root, p, found, ct),
                    "ollama" => await OllamaAsync(root, p, found, ct),
                    _ => false,
                };
        }

        foreach (Found f in found)
        {
            if (f.Vision == null && GuessVision(f.Id) is bool v) { f.Vision = v; f.VisionSource = Lang.T("provider.source.guessed"); }
            if (f.Context == null && GuessContext(f.Id) is int c) { f.Context = c; f.ContextSource = Lang.T("provider.source.guessed"); }
        }
        p.Cache = new ProviderCache
        {
            Url = url, Server = server, Fetched = DateTime.Now,
            Models = found.Select(f => new CachedModel
            {
                Id = f.Id, Name = f.Name, Vision = f.Vision, VisionSource = f.VisionSource, Video = f.Video, VideoSource = f.VideoSource, Context = f.Context, ContextSource = f.ContextSource, Type = f.Type,
            }).ToList(),
        };
        return FromCache(p, p.Cache, null);
    }

    /// <summary>Ergebnis aus dem gespeicherten Abruf; mit error = Anbieter gestört, letzter Stand.</summary>
    public static ProviderResult FromCache(Provider p, ProviderCache cache, string? error) => new(p,
        cache.Models.Select(f => new ProviderModel(p, f.Id, f.Name, f.Vision, f.VisionSource, f.Context, f.ContextSource, LikelyChat(f.Id, f.Type),
                                         f.Video, f.VideoSource))
            .OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
        error, error != null ? cache.Fetched : null);

    /// <summary>Zwischenstand eines Modells beim Erkennen.</summary>
    private sealed class Found(string id)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = id;
        public bool? Vision { get; set; }
        public string VisionSource { get; set; } = "";
        public bool? Video { get; set; }
        public string VideoSource { get; set; } = "";
        public int? Context { get; set; }
        public string ContextSource { get; set; } = "";
        /// <summary>Art laut Server („embedding“, „vlm“ …), falls gemeldet.</summary>
        public string? Type { get; set; }
    }

    /// <summary>Bekannte Felder verschiedener Anbieter auswerten.</summary>
    private static void ReadFields(JsonNode? m, Found f, string source)
    {
        if (m is not JsonObject) return;
        int? context = Number(m["context_length"]) ?? Number(m["context_window"]) ?? Number(m["max_context_length"])
                       ?? Number(m["max_model_len"]) ?? Number(m["max_input_tokens"]) ?? Number(m["top_provider"]?["context_length"])
                       ?? Number(m["meta"]?["n_ctx"]) ?? Number(m["meta"]?["n_ctx_train"]) ?? Number(m["model_info"]?["max_input_tokens"])
                       ?? Number(m["limits"]?["max_input_tokens"]) ?? Number(m["inputTokenLimit"]);
        if (context is > 0 && f.Context == null) { f.Context = context; f.ContextSource = source; }

        bool? vision = null;
        if (m["architecture"]?["input_modalities"] is JsonArray im) vision = im.Any(x => Text(x) == "image");
        else if (m["input_modalities"] is JsonArray im2) vision = im2.Any(x => Text(x) == "image");
        else if (Text(m["architecture"]?["modality"]) is string modality) vision = modality.Split("->")[0].Contains("image");
        if (vision == null && m["capabilities"] is JsonObject caps && Bool(caps["vision"]) is bool cv) vision = cv;
        if (vision == null && m["capabilities"] is JsonArray capList) vision = capList.Any(x => Text(x) == "vision");
        if (vision == null && (Bool(m["supports_vision"]) ?? Bool(m["model_info"]?["supports_vision"]) ?? Bool(m["vision"])) is bool sv) vision = sv;
        if (Text(m["type"]) is string type)
        {
            f.Type = type;
            if (vision == null && type == "vlm") vision = true;
        }
        if (vision != null && f.Vision == null) { f.Vision = vision; f.VisionSource = source; }

        // Video: nur aus Angaben des Anbieters (z. B. OpenRouter input_modalities, capabilities, supports_video)
        bool? video = null;
        if (m["architecture"]?["input_modalities"] is JsonArray vm) video = vm.Any(x => Text(x) == "video");
        else if (m["input_modalities"] is JsonArray vm2) video = vm2.Any(x => Text(x) == "video");
        else if (Text(m["architecture"]?["modality"]) is string vmod) video = vmod.Split("->")[0].Contains("video");
        if (video == null && m["capabilities"] is JsonObject vcaps && Bool(vcaps["video"]) is bool cvid) video = cvid;
        if (video == null && m["capabilities"] is JsonArray vcapList) video = vcapList.Any(x => Text(x) == "video");
        if (video == null && (Bool(m["supports_video"]) ?? Bool(m["model_info"]?["supports_video"])) is bool sv2) video = sv2;
        if (video != null && f.Video == null) { f.Video = video; f.VideoSource = source; }
    }

    /// <summary>LiteLLM-Proxy: /model/info (bzw. /v1/model/info) mit max_input_tokens und supports_vision.</summary>
    private static async Task<bool> LiteLlmAsync(string root, string api, Provider p, List<Found> found, CancellationToken ct)
    {
        JsonNode? j = (await GetJsonAsync(root + "/model/info", p, 6000, ct)).Json ?? (await GetJsonAsync(api + "/model/info", p, 6000, ct)).Json;
        if (j?["data"] is not JsonArray data) return false;
        foreach (JsonNode? m in data)
        {
            if (Text(m?["model_name"]) is not string id || found.FirstOrDefault(f => f.Id == id) is not Found f) continue;
            ReadFields(m, f, "LiteLLM");
        }
        return true;
    }

    /// <summary>LM Studio: /api/v0/models mit type (vlm) und max_context_length.</summary>
    private static async Task<bool> LmStudioAsync(string root, Provider p, List<Found> found, CancellationToken ct)
    {
        JsonNode? j = (await GetJsonAsync(root + "/api/v0/models", p, 6000, ct)).Json;
        if (j?["data"] is not JsonArray data) return false;
        foreach (JsonNode? m in data)
            if (Text(m?["id"]) is string id && found.FirstOrDefault(f => f.Id == id) is Found f) ReadFields(m, f, "LM Studio");
        return true;
    }

    /// <summary>llama.cpp-Server (ein Modell): /props mit modalities.vision und n_ctx.</summary>
    private static async Task<bool> LlamaCppAsync(string root, Provider p, List<Found> found, CancellationToken ct)
    {
        if (found.Count != 1) return false;
        JsonNode? j = (await GetJsonAsync(root + "/props", p, 6000, ct)).Json;
        if (j?["default_generation_settings"] == null && j?["modalities"] == null) return false;
        Found f = found[0];
        if (f.Vision == null && Bool(j["modalities"]?["vision"]) is bool v) { f.Vision = v; f.VisionSource = "llama.cpp"; }
        if (f.Context == null && Number(j["default_generation_settings"]?["n_ctx"]) is int c and > 0) { f.Context = c; f.ContextSource = "llama.cpp"; }
        return true;
    }

    /// <summary>Ollama: /api/show je Modell (capabilities, *.context_length) – nur wenn /api/tags antwortet, höchstens 60 Modelle.</summary>
    private static async Task<bool> OllamaAsync(string root, Provider p, List<Found> found, CancellationToken ct)
    {
        if ((await GetJsonAsync(root + "/api/tags", p, 5000, ct)).Json?["models"] is not JsonArray) return false;
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(found.Where(f => f.Vision == null || f.Context == null).Take(60).Select(async f =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var body = new StringContent(new JsonObject { ["model"] = f.Id }.ToJsonString(), Encoding.UTF8, "application/json");
                JsonNode? j = await SendJsonAsync(Request(HttpMethod.Post, root + "/api/show", p, body), 8000, ct);
                if (j == null) return;
                if (f.Vision == null && j["capabilities"] is JsonArray caps) { f.Vision = caps.Any(x => Text(x) == "vision"); f.VisionSource = "Ollama"; }
                if (f.Context == null && j["model_info"] is JsonObject info
                    && info.FirstOrDefault(kv => kv.Key.EndsWith(".context_length", StringComparison.Ordinal)).Value is JsonNode n
                    && Number(n) is int c and > 0)
                { f.Context = c; f.ContextSource = "Ollama"; }
            }
            finally { gate.Release(); }
        }));
        return true;
    }

    private static readonly Regex VisionName = new(
        @"vision|(^|[-_/.:])vl([-_/.:]|\d|$)|llava|pixtral|bakllava|moondream|minicpm-?v|internvl|cogvlm|molmo|idefics|smolvlm|" +
        @"qwen[\d.]*-?omni|gpt-4o|gpt-4\.1|gpt-4-turbo|gpt-5|o3|o4-mini|gemini|claude-(3|opus|sonnet|haiku|4)|llama-?4|" +
        @"gemma-?3(?!.*1b)|gemma-?3n|mistral-small-3\.[12]|mistral-medium|phi-?4-multimodal|kimi-vl|glm-4\.?\dv",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Bildfähigkeit am Namen vermuten; null = keine Anhaltspunkte.</summary>
    public static bool? GuessVision(string id) => VisionName.IsMatch(id) ? true : null;

    /// <summary>Kontext am Namen vermuten („-128k“, „32k“); null = keine Angabe im Namen.</summary>
    public static int? GuessContext(string id)
    {
        Match m = Regex.Match(id, @"(?<![\d.])(\d{1,4})k(?![a-z])", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out int k) && k is >= 2 and <= 2048 ? k * 1024 : null;
    }

    private static readonly Regex NotChat = new(
        @"embed|rerank|whisper|tts|speech|transcri|audio|dall-?e|stable-?diffusion|sdxl|flux|imagen|moderation|guard|" +
        @"text-similarity|davinci-00|babbage|ada-00",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Taugt das Modell zum Chatten/Übersetzen (keine Embeddings, Sprache, Bilderzeugung)?</summary>
    public static bool LikelyChat(string id, string? type) =>
        type is not ("embedding" or "embeddings" or "audio" or "image") && !NotChat.IsMatch(id);

    /// <summary>Kontextgröße kurz: 8192 → „8k“, 131072 → „128k“, 1048576 → „1M“.</summary>
    public static string ShortContext(int tokens) =>
        tokens >= 1024 * 1024 && tokens % (1024 * 1024) == 0 ? $"{tokens / (1024 * 1024)}M"
        : tokens >= 1000 ? $"{Math.Round(tokens / 1024.0):0}k" : tokens.ToString();

    // ---------------------------------------------------------------- HTTP

    private static async Task<(JsonNode? Json, int Status)> GetJsonAsync(string url, Provider p, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            using HttpRequestMessage request = Request(HttpMethod.Get, url, p);
            using HttpResponseMessage r = await Http.SendAsync(request, cts.Token);
            if (!r.IsSuccessStatusCode) return (null, (int)r.StatusCode);
            string body = await r.Content.ReadAsStringAsync(cts.Token);
            try { return (JsonNode.Parse(body), (int)r.StatusCode); }
            catch { return (null, 404); }   // keine JSON-Antwort (z. B. eine Webseite): gilt wie „nicht gefunden“
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (null, 0); }
    }

    private static async Task<JsonNode?> SendJsonAsync(HttpRequestMessage request, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using (request)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeoutMs);
                using HttpResponseMessage r = await Http.SendAsync(request, cts.Token);
                return r.IsSuccessStatusCode ? JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token)) : null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : null;
    private static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue(out bool b) ? b : null;

    private static int? Number(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out long l)) return (int)Math.Min(l, int.MaxValue);
        if (v.TryGetValue(out double d)) return (int)Math.Min(d, int.MaxValue);
        if (v.TryGetValue(out string? s) && long.TryParse(s, out long p)) return (int)Math.Min(p, int.MaxValue);
        return null;
    }
}
