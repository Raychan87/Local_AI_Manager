using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

internal sealed class CivitaiFile
{
    public string Name = "", Url = "";
    public string? Sha256;
    public long Size;
    public bool Primary;
}

internal sealed class CivitaiVersion
{
    public long Id;
    public string Name = "", BaseModel = "";
    public List<string> Trigger = new();
    public List<CivitaiFile> Files = new();
    public List<(string Url, int NsfwLevel)> Images = new();
    public DateTime? Date;
    /// <summary>Unsere Familie (anima, illustrious …) oder null, wenn kein Rezept dazu passt.</summary>
    public string? Family => Civitai.FamilyOf(BaseModel);
    public CivitaiFile? FileName => Files.FirstOrDefault(d => d.Primary) ?? Files.FirstOrDefault();
}

internal sealed class CivitaiModel
{
    public long Id;
    public string Name = "", NodeType = "", Creator = "", Description = "";
    public bool Nsfw;
    public long Downloads, Thumb;
    public List<string> Tags = new();
    public List<CivitaiVersion> Versions = new();
    public string Page => $"https://civitai.com/models/{Id}";
}

/// <summary>
/// Civitai-API (öffentlich, ohne Konto): Modelle suchen, Details lesen. Herunterladen geht über die Download-Adresse
/// der Version; manche Modelle verlangen dafür eine Anmeldung → kostenloser API-Key als CIVITAI_TOKEN.
/// </summary>
internal static class Civitai
{
    /// <summary>Unsere Modell-Familie → Basismodell-Namen bei Civitai.</summary>
    public static readonly Dictionary<string, string[]> Base = new()
    {
        ["anima"] = new[] { "Anima" },
        ["illustrious"] = new[] { "Illustrious", "NoobAI" },
        ["pony"] = new[] { "Pony" },
        ["krea2"] = new[] { "Krea 2" },
        ["moss"] = new[] { "MOSS Image" },
        ["flux2klein"] = new[] { "Flux.2 Klein 4B" },
        ["zimage"] = new[] { "ZImageTurbo" },
        ["ernie"] = new[] { "Ernie" },
    };

    public static string? FamilyOf(string baseModel) =>
        Base.FirstOrDefault(x => x.Value.Contains(baseModel, StringComparer.OrdinalIgnoreCase)).Key;

    /// <summary>Kategorie bei Civitai (Tag) → unsere Art (kind). "character" legt eine Figur statt eines Extras an.</summary>
    public static readonly (string Tag, string Kind, string Label)[] Categories =
    {
        ("", "", Lang.T("images.allTypes")), ("style", "style", Lang.T("images.style")), ("clothing", "clothing", Lang.T("images.clothing")), ("character", "character", Lang.T("images.characterCharacter")),
        ("poses", "pose", Lang.T("images.pose")), ("action", "action", Lang.T("images.action")), ("background", "background", Lang.T("images.background")),
        ("buildings", "building", Lang.T("images.building")), ("vehicle", "vehicle", Lang.T("images.vehicle")), ("objects", "object", Lang.T("images.object")),
        ("concept", "concept", Lang.T("images.concept")), ("assets", "asset", "Asset"),
    };

    public static string KindFromTags(IEnumerable<string> tags)
    {
        var t = tags.Select(x => x.ToLowerInvariant()).ToHashSet();
        foreach (var (tag, kind, _) in Categories.Skip(1))
            if (t.Contains(tag) || t.Contains(tag.TrimEnd('s'))) return kind;
        return "other";
    }

    private static HttpClient Http => LlamaModels.Http;

    /// <summary>LoRAs suchen. familien = unsere Familien (leer = alle), tag = Civitai-Kategorie.</summary>
    public static async Task<(List<CivitaiModel> Items, string? NextCursor)> SearchAsync(string text, string tag, IEnumerable<string> families,
                                                                              string sorting, bool nsfw, string? nextCursor, CancellationToken ct)
    {
        string url = nextCursor ?? Address(text, tag, families, sorting, nsfw);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        using HttpResponseMessage r = await Http.GetAsync(url, cts.Token);
        r.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        var list = new List<CivitaiModel>();
        if (Json.Field(doc.RootElement, "items") is JsonElement items && items.ValueKind == JsonValueKind.Array)
            foreach (JsonElement m in items.EnumerateArray()) list.Add(Read(m));
        string? next = Json.Field(doc.RootElement, "metadata") is JsonElement md ? Json.Text(md, "nextPage") : null;
        return (list, next);
    }

    private static string Address(string text, string tag, IEnumerable<string> families, string sorting, bool nsfw)
    {
        var q = new List<string> { "limit=40", "types=LORA", "types=LoCon", "types=DoRA", "sort=" + Uri.EscapeDataString(sorting) };
        if (!string.IsNullOrWhiteSpace(text)) q.Add("query=" + Uri.EscapeDataString(text.Trim()));
        if (tag.Length > 0) q.Add("tag=" + Uri.EscapeDataString(tag));
        foreach (string f in families)
            foreach (string b in Base.GetValueOrDefault(f) ?? Array.Empty<string>()) q.Add("baseModels=" + Uri.EscapeDataString(b));
        if (!nsfw) q.Add("nsfw=false");
        return "https://civitai.com/api/v1/models?" + string.Join("&", q);
    }

    /// <summary>Modell-ID aus einer Adresse wie civitai.com/models/2988535/…?modelVersionId=3396789.</summary>
    public static (long Model, long? Version)? FromUrl(string text)
    {
        Match m = Regex.Match(text, @"civitai\.(?:com|green)/models/(\d+)(?:[^?\s]*\?(?:.*&)?modelVersionId=(\d+))?");
        if (!m.Success) return null;
        return (long.Parse(m.Groups[1].Value), m.Groups[2].Success ? long.Parse(m.Groups[2].Value) : null);
    }

    public static async Task<CivitaiModel> ModelAsync(long id, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using HttpResponseMessage r = await Http.GetAsync($"https://civitai.com/api/v1/models/{id}", cts.Token);
        if ((int)r.StatusCode == 404) throw new Exception(Lang.T("images.model0DoesNot", id));
        r.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        return Read(doc.RootElement);
    }

    private static CivitaiModel Read(JsonElement m)
    {
        var x = new CivitaiModel
        {
            Id = (long)(Json.Number(m, "id") ?? 0), Name = Json.Text(m, "name") ?? "", NodeType = Json.Text(m, "type") ?? "",
            Nsfw = Json.Field(m, "nsfw") is JsonElement n && n.ValueKind == JsonValueKind.True, Tags = Json.Items(m, "tags").ToList(),
            Description = StripHtml(Json.Text(m, "description") ?? ""),
        };
        if (Json.Field(m, "creator") is JsonElement c) x.Creator = Json.Text(c, "username") ?? "";
        if (Json.Field(m, "stats") is JsonElement s)
        {
            x.Downloads = (long)(Json.Number(s, "downloadCount") ?? 0);
            x.Thumb = (long)(Json.Number(s, "thumbsUpCount") ?? 0);
        }
        if (Json.Field(m, "modelVersions") is JsonElement vs && vs.ValueKind == JsonValueKind.Array)
            foreach (JsonElement v in vs.EnumerateArray())
            {
                var ver = new CivitaiVersion
                {
                    Id = (long)(Json.Number(v, "id") ?? 0), Name = Json.Text(v, "name") ?? "", BaseModel = Json.Text(v, "baseModel") ?? "",
                    Trigger = Json.Items(v, "trainedWords").Select(t => t.Trim().TrimEnd(',')).Where(t => t.Length > 0).ToList(),
                };
                if (DateTime.TryParse(Json.Text(v, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime d)) ver.Date = d.ToLocalTime();
                if (Json.Field(v, "files") is JsonElement fs && fs.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement f in fs.EnumerateArray())
                    {
                        if (Json.Text(f, "type") is string type && type != "Model") continue;
                        ver.Files.Add(new CivitaiFile
                        {
                            Name = Json.Text(f, "name") ?? "", Url = Json.Text(f, "downloadUrl") ?? "",
                            Size = (long)((Json.Number(f, "sizeKB") ?? 0) * 1024),
                            Sha256 = Json.Field(f, "hashes") is JsonElement h ? Json.Text(h, "SHA256")?.ToLowerInvariant() : null,
                            Primary = Json.Field(f, "primary") is JsonElement p && p.ValueKind == JsonValueKind.True,
                        });
                    }
                if (Json.Field(v, "images") is JsonElement bs && bs.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement b in bs.EnumerateArray())
                        if (Json.Text(b, "type") is null or "image" && Json.Text(b, "url") is string u)
                            ver.Images.Add((u, (int)(Json.Number(b, "nsfwLevel") ?? 1)));
                x.Versions.Add(ver);
            }
        return x;
    }

    /// <summary>Vorschaubild in kleiner Größe laden (Civitai skaliert über "/width=…/" im Pfad). Liefert die Bilddatei.</summary>
    public static async Task<byte[]?> PreviewAsync(string url, CancellationToken ct)
    {
        try
        {
            string small = Regex.Replace(url, @"/(original=true|width=\d+)/", "/width=450/");
            if (small == url) small = Regex.Replace(url, @"/([^/]+)$", "/width=450/$1");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            return await Http.GetByteArrayAsync(small, cts.Token);
        }
        catch { return null; }
    }

    private static string StripHtml(string html)
    {
        string t = Regex.Replace(html, @"<(br|/p|/li|/h\d)\s*/?>", "\n", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, "<[^>]+>", "");
        t = System.Net.WebUtility.HtmlDecode(t);
        t = Regex.Replace(t, @"[ \t]+", " ");
        t = Regex.Replace(t, @"\n\s*\n+", "\n\n");
        return t.Trim();
    }

    /// <summary>Kurzname für Ordner und Parameter: "French Maid Dress" → "french_maid_dress".</summary>
    public static string ShortName(string name)
    {
        string n = name.ToLowerInvariant()
            .Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("ß", "ss");
        n = Regex.Replace(n, @"\(.*?\)|\[.*?\]", " ");
        n = Regex.Replace(n, "[^a-z0-9]+", "_").Trim('_');
        if (n.Length > 40) n = n[..40].TrimEnd('_');
        return n.Length > 0 ? n : "extra";
    }
}
