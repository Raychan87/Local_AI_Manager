using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Chat;

internal sealed record McpTool(string Name, string Description, JsonNode Schema);

internal sealed record McpImage(byte[] Data, string Mime);

/// <summary>Lebenszeichen eines laufenden Bildauftrags (ComfyUI-Stand vom Local AI Manager über den Bild-MCP).</summary>
internal sealed record McpProgress(string Text, string? Comfy, int? Step, int? Max, int? Pass, int? Queued, int? Seconds)
{
    /// <summary>Plan des Bild-MCP für diesen Auftrag: Teil x/N, Anteil am ganzen Auftrag (0…1), Kachel; Parts 0 = kein Plan.</summary>
    public int Part { get; init; }
    public int Parts { get; init; }
    public double Done { get; init; }
    public int Tile { get; init; }
    public int Tiles { get; init; }
}

internal sealed class McpResult
{
    public string Text { get; set; } = "";
    public List<McpImage> Images { get; } = new();
    public List<string> Downloads { get; } = new();
    public bool Error { get; set; }
}

/// <summary>
/// Bild-MCP des Local AI Managers über HTTP (Port 9294): Werkzeuge, Aufrufe, Hochladen, Download.
/// Pfade (/health, /upload, /images) und Schlüssel der Fortschrittsmeldungen kommen vom ComfyUI-MCP.
/// </summary>
internal sealed class McpClient : IDisposable
{
    private readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private string baseUrl = "";
    private int nextId = 1;

    public List<McpTool> Tools { get; private set; } = new();
    public bool Connected { get; private set; }
    /// <summary>Bild-MCP auf diesem PC (Loopback-Adresse): Dateien als Pfad übergeben statt hochladen.</summary>
    public bool IsLocal => Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? u) && u.IsLoopback;

    public void Configure(string baseAddress, string key)
    {
        baseUrl = baseAddress.TrimEnd('/');
        http.DefaultRequestHeaders.Authorization = key.Length > 0 ? new AuthenticationHeaderValue("Bearer", key) : null;
        Connected = false;
        Tools = new();
    }

    public void Dispose() => http.Dispose();

    public async Task<bool> IsHealthyAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(3000);
            using HttpResponseMessage r = await http.GetAsync(baseUrl + "/health", cts.Token);
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>initialize + tools/list. Gibt false zurück, wenn der Bild-MCP nicht erreichbar ist.</summary>
    public async Task<bool> ConnectAsync()
    {
        try
        {
            await RpcAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "Local AI Chat", ["version"] = "1.0" },
            }, null, CancellationToken.None, 15000);
            JsonNode? r = await RpcAsync("tools/list", new JsonObject(), null, CancellationToken.None, 30000);
            Tools = (r?["tools"]?.AsArray() ?? new JsonArray())
                .Select(t => new McpTool(t?["name"]?.GetValue<string>() ?? "", t?["description"]?.GetValue<string>() ?? "",
                                         t?["inputSchema"]?.DeepClone() ?? new JsonObject { ["type"] = "object" }))
                .Where(t => t.Name.Length > 0).ToList();
            Connected = true;
        }
        catch { Connected = false; Tools = new(); }
        return Connected;
    }

    /// <summary>Werkzeug aufrufen; onProgress bekommt Lebenszeichen wie "läuft seit 45 s".</summary>
    public async Task<McpResult> CallAsync(string name, JsonObject arguments, Action<McpProgress>? onProgress, CancellationToken ct)
    {
        JsonNode? r = await RpcAsync("tools/call", new JsonObject
        {
            ["name"] = name, ["arguments"] = arguments,
            ["_meta"] = new JsonObject { ["progressToken"] = "chat-" + nextId },
        }, onProgress, ct, 0);
        var result = new McpResult { Error = r?["isError"] is JsonValue v && v.TryGetValue(out bool b) && b };
        var text = new StringBuilder();
        foreach (JsonNode? c in r?["content"]?.AsArray() ?? new JsonArray())
        {
            string type = c?["type"]?.GetValue<string>() ?? "";
            if (type == "text") text.AppendLine(c!["text"]?.GetValue<string>());
            else if (type == "image" && c!["data"]?.GetValue<string>() is string d)
                result.Images.Add(new McpImage(Convert.FromBase64String(d), c["mimeType"]?.GetValue<string>() ?? "image/png"));
        }
        result.Text = text.ToString().Trim();
        // Download-Links (volle Größe) aus dem Text – die stellt der Bild-MCP ans Ende
        foreach (Match m in Regex.Matches(result.Text, @"https?://\S+/images/\S+"))
            result.Downloads.Add(m.Value.TrimEnd('.', ',', ')'));
        return result;
    }

    /// <summary>Bild zum PC schicken (POST /upload) → "upload:&lt;name&gt;".</summary>
    public async Task<string> UploadAsync(byte[] data, string name, CancellationToken ct)
    {
        using var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using HttpResponseMessage r = await http.PostAsync($"{baseUrl}/upload?name={Uri.EscapeDataString(name)}", content, ct);
        string text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new Exception(Lang.T("mcp.uploadFailed", text));
        return JsonNode.Parse(text)?["image"]?.GetValue<string>() ?? throw new Exception(Lang.T("mcp.noUploadName"));
    }

    /// <summary>
    /// Animation (GIF, WebP, MP4, WebM) vom Bild-Server in Einzelbilder zerlegen lassen (ffmpeg auf dem PC mit dem Manager) –
    /// für den Fall, dass der eingebaute Browser des Chats sie nicht zerlegen kann. Ergebnis: PNGs samt Zeitpunkt und Länge.
    /// </summary>
    public async Task<(List<NewFrame> Frames, double? Duration)> FramesAsync(byte[] data, string name, int count, CancellationToken ct)
    {
        using var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using HttpResponseMessage r = await http.PostAsync($"{baseUrl}/frames?name={Uri.EscapeDataString(name)}&count={count}", content, ct);
        string text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new Exception(Lang.T("mcp.framesFailed", text));
        JsonNode? j = JsonNode.Parse(text);
        var frames = (j?["frames"]?.AsArray() ?? new JsonArray())
            .Select(f => new NewFrame(Convert.FromBase64String(f!["data"]!.GetValue<string>()), f["t"]?.GetValue<double>())).ToList();
        return (frames, j?["duration"]?.GetValue<double>());
    }

    /// <summary>Datei in voller Größe vom Bild-MCP laden (/images/…, mit Key).</summary>
    public async Task<byte[]> DownloadAsync(string url, CancellationToken ct)
    {
        // Adresse kann vom Bild-MCP mit einem anderen Hostnamen kommen – Pfad an unsere Adresse hängen
        int i = url.IndexOf("/images/", StringComparison.Ordinal);
        return await http.GetByteArrayAsync(i >= 0 ? baseUrl + url[i..] : url, ct);
    }

    // ---------------- Bilder-Ordner des PCs (Dateibereich → „Bilder“); Pfade relativ zum Bilder-Ordner, mit „/“

    /// <summary>Liste der fertigen Bilder (GET /images/), neueste zuerst.</summary>
    public async Task<JsonArray> ListImagesAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(30000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/images/", cts.Token);
        string text = await r.Content.ReadAsStringAsync(cts.Token);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) throw new Exception(Lang.T("mcp.restart.images"));
        if (!r.IsSuccessStatusCode) throw new Exception(Lang.T("mcp.name") + $": {(int)r.StatusCode} {text.Truncate(200)}");
        // Das "images"-Array hängt noch am geparsten Objekt; losgelöst zurückgeben (DeepClone), sonst wirft
        // das Wiedereinhängen in die Antwort an die Oberfläche „The node already has a parent".
        JsonArray? images = (JsonNode.Parse(text) as JsonObject)?["images"] as JsonArray;
        return images is null ? new JsonArray() : images.DeepClone().AsArray();
    }

    private static string Escape(string rel) => string.Join("/", rel.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Vorschaubild (JPEG) eines Bildes.</summary>
    public async Task<byte[]> ThumbAsync(string rel, CancellationToken ct) => await http.GetByteArrayAsync(baseUrl + "/thumbs/" + Escape(rel), ct);

    /// <summary>Figuren für die Karten im Bilder-Reiter (GET /characters): name, display_name, outfits, adult, image.</summary>
    public async Task<JsonArray> CharactersAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(15000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/characters", cts.Token);
        string text = await r.Content.ReadAsStringAsync(cts.Token);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) throw new Exception(Lang.T("mcp.restart.characters"));
        if (!r.IsSuccessStatusCode) throw new Exception(Lang.T("mcp.name") + $": {(int)r.StatusCode} {text.Truncate(200)}");
        JsonArray? list = (JsonNode.Parse(text) as JsonObject)?["characters"] as JsonArray;
        return list is null ? new JsonArray() : list.DeepClone().AsArray();
    }

    /// <summary>Prompt, Seed, Rezept usw. eines fertigen Bildes (aus dem PNG, <c>GET /image-info/&lt;pfad&gt;</c>);
    /// null, wenn das Bild fehlt oder der Bild-MCP die Adresse noch nicht kennt.</summary>
    public async Task<JsonObject?> ImageInfoAsync(string rel, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(15000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/image-info/" + Escape(rel), cts.Token);
        if (!r.IsSuccessStatusCode) return null;
        return JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token)) as JsonObject;
    }

    /// <summary>Eigenschaften einer Datei im Bilder-Ordner (Format, Auflösung, Größe, Datum, Animation, Zusatzformate;
    /// <c>GET /image-props/&lt;pfad&gt;</c>); null, wenn das Bild fehlt oder der Bild-MCP die Adresse noch nicht kennt.</summary>
    public async Task<JsonObject?> ImagePropsAsync(string rel, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(15000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/image-props/" + Escape(rel), cts.Token);
        if (!r.IsSuccessStatusCode) return null;
        return JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token)) as JsonObject;
    }

    /// <summary>Rezept → Modellfamilie (für die Figuren- und Extras-Karten: nur passende zeigen); leer bei älterem Bild-MCP.</summary>
    public async Task<JsonObject> RecipeFamiliesAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(15000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/characters", cts.Token);
        if (!r.IsSuccessStatusCode) return new JsonObject();
        return (JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token)) as JsonObject)?["recipe_families"]?.DeepClone() as JsonObject ?? new JsonObject();
    }

    /// <summary>Private Zusatzkarten des Bild-MCP (cards.local.json, z. B. NSFW); leer, wenn es keine gibt oder der Bild-MCP
    /// die Adresse noch nicht kennt.</summary>
    public async Task<JsonArray> LocalCardsAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(15000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/cards", cts.Token);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return new JsonArray();
        string text = await r.Content.ReadAsStringAsync(cts.Token);
        if (!r.IsSuccessStatusCode) throw new Exception(Lang.T("mcp.name") + $": {(int)r.StatusCode} {text.Truncate(200)}");
        JsonArray? list = (JsonNode.Parse(text) as JsonObject)?["categories"] as JsonArray;
        return list is null ? new JsonArray() : list.DeepClone().AsArray();
    }

    /// <summary>Extras (Zusatz-LoRAs) für die Karten; leer, wenn der Bild-MCP die Adresse noch nicht kennt.</summary>
    public async Task<JsonArray> ExtrasAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(15000);
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/extras", cts.Token);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) throw new Exception(Lang.T("mcp.restart.extras"));
        string text = await r.Content.ReadAsStringAsync(cts.Token);
        if (!r.IsSuccessStatusCode) throw new Exception(Lang.T("mcp.name") + $": {(int)r.StatusCode} {text.Truncate(200)}");
        JsonArray? list = (JsonNode.Parse(text) as JsonObject)?["extras"] as JsonArray;
        return list is null ? new JsonArray() : list.DeepClone().AsArray();
    }

    /// <summary>Kartenbild (JPEG) einer Figur (kind "characters") oder eines Extras ("extras"): reference.png bzw.
    /// Vorschau von Civitai. NsfwLevel wie bei Civitai (1 jugendfrei, 4 freizügig, 8+ explizit); null = kein Bild.</summary>
    public async Task<(byte[] Data, int NsfwLevel)?> CardImageAsync(string kind, string name, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(60000);   // erster Abruf lädt ggf. erst von Civitai
        using HttpResponseMessage r = await http.GetAsync(baseUrl + "/" + kind + "/" + Uri.EscapeDataString(name) + "/image", cts.Token);
        if (!r.IsSuccessStatusCode) return null;
        int level = r.Headers.TryGetValues("X-Nsfw-Level", out var v) && int.TryParse(v.FirstOrDefault(), out int l) ? l : 1;
        return (await r.Content.ReadAsByteArrayAsync(cts.Token), level);
    }

    /// <summary>Bild in voller Größe.</summary>
    public async Task<byte[]> ImageAsync(string rel, CancellationToken ct) => await http.GetByteArrayAsync(baseUrl + "/images/" + Escape(rel), ct);

    /// <summary>Bild auf dem PC in den Papierkorb.</summary>
    public async Task DeleteImageAsync(string rel, CancellationToken ct, bool siblings = false)
    {
        // siblings: auch die Zusatzformate desselben Bildes (gleicher Name, andere Endung)
        using var content = new StringContent(new JsonObject { ["path"] = rel, ["siblings"] = siblings }.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage r = await http.PostAsync(baseUrl + "/images/delete", content, ct);
        if (!r.IsSuccessStatusCode)
        {
            string text = await r.Content.ReadAsStringAsync(ct);
            string? error = null;
            try { error = JsonNode.Parse(text)?["error"]?.GetValue<string>(); } catch { }
            throw new Exception(error ?? Lang.T("mcp.name") + $": {(int)r.StatusCode}");
        }
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? (int)d : null;

    private async Task<JsonNode?> RpcAsync(string method, JsonObject parameters, Action<McpProgress>? onProgress, CancellationToken ct, int timeoutMs)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutMs > 0) cts.CancelAfter(timeoutMs);
        int id = nextId++;
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/mcp") { Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        using HttpResponseMessage r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if ((int)r.StatusCode == 401) throw new Exception(Lang.T("mcp.badKey"));
        r.EnsureSuccessStatusCode();
        JsonNode? response = null;
        if (r.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            using var reader = new StreamReader(await r.Content.ReadAsStreamAsync(cts.Token), Encoding.UTF8);
            while (await reader.ReadLineAsync(cts.Token) is string line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                JsonNode? j = JsonNode.Parse(line[5..]);
                if (j?["method"]?.GetValue<string>() == "notifications/progress")
                {
                    JsonNode? p = j["params"];
                    onProgress?.Invoke(new McpProgress(p?["message"]?.GetValue<string>() ?? Lang.T("mcp.running"), p?["comfy"]?.GetValue<string>(),
                        Int(p?["step"]), Int(p?["max"]), Int(p?["pass"]), Int(p?["queued"]), Int(p?["seconds"]))
                    {
                        Part = Int(p?["part"]) ?? 0, Parts = Int(p?["parts"]) ?? 0, Tile = Int(p?["tile"]) ?? 0, Tiles = Int(p?["tiles"]) ?? 0,
                        Done = p?["done"] is JsonValue d && d.TryGetValue(out double done) ? done : 0,
                    });
                }
                else if (j?["id"] != null) { response = j; break; }
            }
        }
        else response = JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        if (response?["error"] is JsonNode e) throw new Exception(Lang.T("mcp.name") + ": " + (e["message"]?.ToString() ?? e.ToJsonString()));
        return response?["result"];
    }
}
