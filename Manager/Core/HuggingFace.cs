using System.Globalization;
using System.Text.Json;

namespace Local_AI_Manager;

/// <summary>Ein Modell-Repo auf Hugging Face mit den Angaben, die die API ohne Download liefert.</summary>
internal sealed class HfModel
{
    public string Id = "";
    public long Downloads, Likes, Parameter, Memory;
    public DateTime? MarkChanged;
    public string? PipelineTask, Architecture, Template, License, Base;
    public int Context;
    public bool Locked;
    /// <summary>Repo enthält eine mmproj-Datei (nur bei der gefilterten Suche abgefragt).</summary>
    public bool HasMmproj;
    public double Trending;
    public List<string> Tags = new();

    /// <summary>Versteht Bilder laut Aufgabe/Tags (die mmproj-Datei entscheidet am Ende).</summary>
    public bool Image => PipelineTask is "image-text-to-text" or "visual-question-answering" or "any-to-any" or "video-text-to-text"
                        || Tags.Any(t => t is "vision" or "multimodal" or "image-text-to-text");
    /// <summary>Versteht Videos laut Aufgabe/Tags; sonst bekommt das Modell im Chat 12 Einzelbilder.</summary>
    public bool Video => PipelineTask is "video-text-to-text" || Tags.Any(t => t is "video" or "video-text-to-text");
    public bool Audio => PipelineTask is "audio-text-to-text" or "any-to-any" || Tags.Contains("audio");
    public bool Tools => Template != null && System.Text.RegularExpressions.Regex.IsMatch(Template, @"\btools\b");
    public bool Thinking => Template != null && System.Text.RegularExpressions.Regex.IsMatch(Template, @"<think>|enable_thinking|reasoning_content", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public string TaskText => PipelineTask switch
    {
        "text-generation" => "Text",
        "image-text-to-text" => Lang.T("models.imageText"),
        "any-to-any" => Lang.T("models.imageAudioText"),
        "audio-text-to-text" => Lang.T("models.audioText"),
        "video-text-to-text" => Lang.T("models.videoText"),
        "visual-question-answering" => Lang.T("models.imageText"),
        null => Lang.T("models.unknown"),
        _ => PipelineTask!,
    };
}

internal static class HuggingFace
{
    private const string Fields = "&expand[]=pipeline_tag&expand[]=downloads&expand[]=likes&expand[]=lastModified&expand[]=gguf&expand[]=tags";

    private static HttpClient Http => LlamaModels.Http;

    /// <summary>Repos suchen (filter: gguf oder exl3); sortierung: downloads, likes, lastModified, trendingScore.
    /// Ohne Suchtext: alle Repos des Filters, nur nach der Sortierung (z. B. die meisten Trends).</summary>
    public static async Task<List<HfModel>> SearchAsync(string text, string sorting, CancellationToken ct, string filter = "gguf",
                                                        bool image = false, bool video = false)
    {
        string search = text.Trim().Length > 0 ? $"search={Uri.EscapeDataString(text.Trim())}&" : "";
        string url = $"https://huggingface.co/api/models?{search}filter={filter}&sort={sorting}&direction=-1{Fields}";
        if (!image && !video) return await QueryAsync(url + "&limit=40", ct);

        // Filter „Bild“ / „Video“ (eins davon genügt). Hugging Face kennt kein Oder: je Kennzeichen eine Abfrage.
        // Bei GGUF zählt nur, wo die mmproj-Datei dabei ist – ohne sie sieht llama.cpp keine Bilder (Entscheidung des
        // Nutzers 13.12.2026); deshalb mehr holen, als gezeigt wird.
        bool gguf = filter == "gguf";
        var tags = new List<string>();
        if (image) tags.Add("image-text-to-text");
        if (video) tags.AddRange(new[] { "video-text-to-text", "video" });
        string more = "&limit=100&expand[]=trendingScore" + (gguf ? "&expand[]=siblings" : "");
        List<HfModel>[] found = await Task.WhenAll(tags.Select(t => QueryAsync($"{url}&filter={t}{more}", ct)));
        IEnumerable<HfModel> all = found.SelectMany(x => x).DistinctBy(m => m.Id)
            .Where(m => ((image && m.Image) || (video && m.Video)) && (!gguf || m.HasMmproj));
        if (tags.Count > 1)   // zusammengeführte Listen neu sortieren
            all = sorting switch
            {
                "likes" => all.OrderByDescending(m => m.Likes),
                "lastModified" => all.OrderByDescending(m => m.MarkChanged),
                "trendingScore" => all.OrderByDescending(m => m.Trending),
                _ => all.OrderByDescending(m => m.Downloads),
            };
        return all.Take(40).ToList();
    }

    private static async Task<List<HfModel>> QueryAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using HttpResponseMessage r = await Http.GetAsync(url, cts.Token);
        r.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        return doc.RootElement.EnumerateArray().Select(Read).ToList();
    }

    /// <summary>Angaben zu einem Repo (inkl. Lizenz und Basismodell).</summary>
    public static async Task<HfModel> InfoAsync(string repo, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using HttpResponseMessage r = await Http.GetAsync($"https://huggingface.co/api/models/{repo}?{Fields[1..]}&expand[]=cardData&expand[]=gated&expand[]=baseModels", cts.Token);
        if ((int)r.StatusCode is 401 or 403) throw HuggingFace.AccessDenied(r, repo);
        if ((int)r.StatusCode == 404) throw new Exception(Lang.T("models.repo0NotFound", repo));
        r.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        HfModel m = Read(doc.RootElement);

        // Basismodell: bei GGUF-Repos steht die eigentliche Aufgabe (Bild/Text) oft nur dort
        if (m.Base != null && (m.PipelineTask == null || m.PipelineTask == "text-generation"))
        {
            try
            {
                using var c2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                c2.CancelAfter(TimeSpan.FromSeconds(10));
                using HttpResponseMessage rb = await Http.GetAsync($"https://huggingface.co/api/models/{m.Base}?expand[]=pipeline_tag", c2.Token);
                if (rb.IsSuccessStatusCode)
                {
                    using JsonDocument db = JsonDocument.Parse(await rb.Content.ReadAsStringAsync(c2.Token));
                    string? task = Json.Text(db.RootElement, "pipeline_tag");
                    if (task != null && task != "text-generation") m.PipelineTask = task;
                    else m.PipelineTask ??= task;
                }
            }
            catch { }
        }
        return m;
    }

    private static HfModel Read(JsonElement e)
    {
        var m = new HfModel
        {
            Id = Json.Text(e, "id") ?? "",
            Downloads = (long)(Json.Number(e, "downloads") ?? 0),
            Likes = (long)(Json.Number(e, "likes") ?? 0),
            PipelineTask = Json.Text(e, "pipeline_tag"),
            Tags = Json.Items(e, "tags").ToList(),
        };
        if (DateTime.TryParse(Json.Text(e, "lastModified"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime d)) m.MarkChanged = d.ToLocalTime();
        if (Json.Field(e, "gguf") is JsonElement g)
        {
            m.Parameter = (long)(Json.Number(g, "total") ?? 0);
            m.Architecture = Json.Text(g, "architecture");
            m.Context = (int)(Json.Number(g, "context_length") ?? 0);
            m.Template = Json.Text(g, "chat_template");
            m.Memory = (long)(Json.Number(g, "totalFileSize") ?? 0);
        }
        string? gated = Json.Text(e, "gated");
        m.Locked = gated != null && gated != "false";
        m.Trending = Json.Number(e, "trendingScore") ?? 0;
        if (Json.Field(e, "siblings") is JsonElement files && files.ValueKind == JsonValueKind.Array)
            m.HasMmproj = files.EnumerateArray().Any(f => Json.Text(f, "rfilename") is string name
                && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(name).Contains("mmproj", StringComparison.OrdinalIgnoreCase));
        if (Json.Field(e, "cardData") is JsonElement card)
        {
            m.License = Json.Text(card, "license_name") ?? Json.Text(card, "license");
            m.Base = Json.Items(card, "base_model").FirstOrDefault();
        }
        m.License ??= m.Tags.FirstOrDefault(t => t.StartsWith("license:"))?[8..];
        m.Base ??= m.Tags.FirstOrDefault(t => t.StartsWith("base_model:") && !t.StartsWith("base_model:quantized:") && t.Count(c => c == ':') == 1)?[11..];
        return m;
    }

    /// <summary>
    /// Meldung bei 401/403 von Hugging Face. Die Fälle unterscheiden sich: ohne Token fehlt die Anmeldung; 401 mit Token =
    /// Token ungültig; 403 mit Token = Token gilt, aber das Konto ist für dieses geschützte Repo nicht freigeschaltet
    /// (Hugging Face: „you are not in the authorized list“) – dann hilft kein neuer Token, nur „Zugang anfordern“ auf der Seite.
    /// </summary>
    public static Exception AccessDenied(HttpResponseMessage r, string repo)
    {
        // kurz halten: steht in einer Zeile unten im Modelle-Fenster
        if (AccessKeys.Read("HF_TOKEN") == null)
            return new Exception(Lang.T("models.protectedRepoEnterA"));
        if ((int)r.StatusCode == 401)
            return new Exception(Lang.T("models.huggingFaceDoesNot"));
        // Bei einem fine-grained Token führt auch das fehlende Recht „Read access to contents of all public gated repos
        // you can access“ zu 403 – steht nicht in der Meldung (zu lang), aber in der Anleitung.
        return new Exception(Lang.T("models.noAccessTheToken"));
    }

    /// <summary>GGUF-Kopf einer Datei im Repo lesen, ohne sie ganz zu laden (bricht nach dem Kopf ab).</summary>
    public static async Task<GgufInfo> HeaderAsync(string repo, string path, long partSize, long total, CancellationToken ct)
    {
        string url = $"https://huggingface.co/{repo}/resolve/main/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, Math.Min(partSize, 64L << 20) - 1);
        using HttpResponseMessage r = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if ((int)r.StatusCode is 401 or 403) throw AccessDenied(r, repo);
        r.EnsureSuccessStatusCode();
        await using Stream s = await r.Content.ReadAsStreamAsync(cts.Token);
        using var buffered = new BufferedStream(s, 1 << 20);
        using var reg = cts.Token.Register(() => { try { s.Dispose(); } catch { } });
        return await Task.Run(() => Gguf.Parse(buffered, partSize, total), cts.Token);
    }

    public static string Number(long n) => n >= 1_000_000 ? $"{n / 1e6:0.#} Mio" : n >= 1000 ? $"{n / 1e3:0.#}k" : n.ToString();
}
