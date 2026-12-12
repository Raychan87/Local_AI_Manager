using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Ein einstellbarer Knoten eines Rezept-Workflows (KSampler, Scheduler …) mit Original- und eigenen Werten.</summary>
internal sealed class CatalogSampler
{
    public string Workflow = "", Id = "", NodeType = "", Title = "";
    public Dictionary<string, object> Values = new(), Local = new();
}

internal sealed class CatalogRecipe
{
    public string Name = "", Folder = "", Area = "", Title = "", Usage = "", PromptHint = "", Model = "", Family = "", Tier = "", Status = "";
    public bool Nsfw, DefaultRecipe, IsDefault, Disabled, InputImage, IsOwn;
    public string DefaultStyle = "", DefaultStyleRecipe = "";
    /// <summary>Prompt-Hinweis aus recipe.json; PromptHint ist der gültige (eigener aus recipes.local.json, sonst dieser).</summary>
    public string PromptHintRecipe = "";
    public bool OwnPromptHint => PromptHint != PromptHintRecipe;
    public List<string> Styles = new(), OwnStyles = new(), Files = new(), MissingNodes = new();
    public List<CatalogSampler> Sampler = new();
}

internal sealed class CatalogFile
{
    public string Key = "", Folder = "", FileName = "", FullPath = "";
    public string? Url, Page, License, Sha256;
    /// <summary>Wofür der Bild-MCP die Datei selbst braucht (in keinem Rezept, z. B. Personenerkennung) – nicht löschen.</summary>
    public string? Purpose;
    public bool Exists;
    public long Size;
    public List<string> Recipes = new(), Characters = new(), Extras = new();
    public string Name => Path.GetFileName(FileName.Replace('\\', '/'));   // '/' trennt unter Windows und Linux
    /// <summary>Gehört zu ComfyUI selbst (Vorschau-Decoder, Konfiguration) – nicht löschen.</summary>
    public bool Internal => Folder is "vae_approx" or "configs";
    public bool Used => Recipes.Count > 0 || Characters.Count > 0 || Extras.Count > 0 || Purpose != null;
}

internal sealed class CatalogLora
{
    public string Family = "", FileName = "", Trigger = "", Key = "", Source = "";
    public double Strength = 1;
    public bool Exists;
}

internal sealed class CatalogCharacter
{
    public string Name = "", Folder = "", Label = "";
    public string? Reference;
    public List<CatalogLora> Loras = new();
    public string FileName => Path.Combine(Folder, "character.json");
}

/// <summary>Ein Extra: Stil-, Kleidungs-, Pose-, Gebäude-LoRA … (ComfyUI-MCP\extras\&lt;name&gt;\extra.json).</summary>
internal sealed class CatalogExtra
{
    public string Name = "", Folder = "", Label = "", Kind = "";
    public List<CatalogLora> Loras = new();
    public string FileName => Path.Combine(Folder, "extra.json");
}

internal sealed class CatalogData
{
    public string ModelsFolder = "";
    public Dictionary<string, string> Areas = new();
    public List<CatalogRecipe> Recipes = new();
    public Dictionary<string, CatalogFile> Files = new(StringComparer.OrdinalIgnoreCase);
    public List<CatalogCharacter> Characters = new();
    public List<CatalogExtra> Extras = new();
    public Dictionary<string, string> ExtraKinds = new();

    /// <summary>Familien, für die mindestens ein eingeschaltetes Rezept alle Dateien hat.</summary>
    public List<string> Families => Recipes.Where(r => !r.Disabled && FilesOf(r).All(d => d.Exists)).Select(r => r.Family).Distinct().OrderBy(f => f).ToList();

    public IEnumerable<CatalogFile> FilesOf(CatalogRecipe r) => r.Files.Select(k => Files.GetValueOrDefault(k)).OfType<CatalogFile>();
    public IEnumerable<CatalogFile> Missing => Files.Values.Where(d => !d.Exists);
}

/// <summary>
/// Daten für das Fenster „ComfyUI“ (Rezepte &amp; Modelle): kommen vom Bild-MCP (comfy_mcp.py --catalog – dort stehen die Regeln, welche
/// Dateien ein Workflow braucht). Eigene Rezept-Anpassungen gehen nach ComfyUI-MCP\recipes.local.json (nicht im Repo),
/// Figuren werden direkt in ihrer character.json geändert.
/// </summary>
internal static class ImageCatalog
{
    public static string LocalFile => Path.Combine(Paths.Mcp, "recipes.local.json");

    public static readonly string[] Sampler =
    {
        "euler", "euler_ancestral", "euler_cfg_pp", "heun", "dpm_2", "dpm_2_ancestral", "lms", "dpmpp_2s_ancestral", "dpmpp_sde",
        "dpmpp_2m", "dpmpp_2m_sde", "dpmpp_3m_sde", "res_multistep", "er_sde", "seeds_2", "seeds_3", "lcm", "uni_pc", "ddim", "deis", "ipndm",
    };

    public static readonly string[] Scheduler = { "simple", "normal", "karras", "exponential", "sgm_uniform", "beta", "linear_quadratic", "kl_optimal", "ddim_uniform" };

    public static async Task<CatalogData> ReadAsync()
    {
        var psi = new ProcessStartInfo(Paths.Python)
        {
            WorkingDirectory = Paths.Mcp, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string a in new[] { "-I", "-X", "utf8", Path.Combine(Paths.Mcp, "comfy_mcp.py"), "--catalog" }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi) ?? throw new Exception(Lang.T("images.comfyuiSPythonDoes"));
        Task<string> disabled = p.StandardOutput.ReadToEndAsync();
        Task<string> err = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(120000);
        await p.WaitForExitAsync(cts.Token);
        string text = await disabled;
        if (p.ExitCode != 0 || !text.TrimStart().StartsWith('{'))
            throw new Exception(Lang.T("images.imageMcpReportsAn") + (await err).Trim().Split('\n').LastOrDefault());
        return Parse(text);
    }

    private static CatalogData Parse(string text)
    {
        using JsonDocument doc = JsonDocument.Parse(text);
        JsonElement w = doc.RootElement;
        var d = new CatalogData { ModelsFolder = Json.Text(w, "models_folder") ?? "" };
        if (Json.Field(w, "areas") is JsonElement b && b.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty x in b.EnumerateObject()) d.Areas[x.Name] = x.Value.GetString() ?? "";

        // Englische Oberfläche: „title_en“/„usage_en“ aus recipe.json, sonst der deutsche Text
        static string Localized(JsonElement e, string n) =>
            (Lang.IsGerman ? null : Json.Text(e, n + "_en") is { Length: > 0 } en ? en : null) ?? Json.Text(e, n) ?? "";
        static bool IsTrue(JsonElement e, string n) => Json.Field(e, n) is JsonElement v && v.ValueKind == JsonValueKind.True;
        static Dictionary<string, object> Values(JsonElement? e)
        {
            var w = new Dictionary<string, object>();
            if (e is JsonElement o && o.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty p in o.EnumerateObject())
                    w[p.Name] = p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetDouble() : (object)(p.Value.ToString());
            return w;
        }

        if (Json.Field(w, "recipes") is JsonElement rz && rz.ValueKind == JsonValueKind.Array)
            foreach (JsonElement x in rz.EnumerateArray())
            {
                var r = new CatalogRecipe
                {
                    Name = Json.Text(x, "name") ?? "?", Folder = Json.Text(x, "folder") ?? "", Area = Json.Text(x, "area") ?? "",
                    Title = Localized(x, "title"), Usage = Localized(x, "usage"), PromptHint = Json.Text(x, "prompt_hint") ?? "",
                    Model = Json.Text(x, "model") ?? "", Family = Json.Text(x, "family") ?? "", Tier = Json.Text(x, "tier") ?? "",
                    Status = Json.Text(x, "status") ?? "", Nsfw = IsTrue(x, "nsfw"), DefaultRecipe = IsTrue(x, "default_recipe"),
                    IsDefault = IsTrue(x, "default"), Disabled = IsTrue(x, "disabled"), InputImage = IsTrue(x, "input_image"),
                    Styles = Json.Items(x, "styles").ToList(), Files = Json.Items(x, "files").ToList(), MissingNodes = Json.Items(x, "missing_nodes").ToList(),
                    OwnStyles = Json.Items(x, "own_styles").ToList(), DefaultStyle = Json.Text(x, "default_style") ?? "",
                    DefaultStyleRecipe = Json.Text(x, "default_style_recipe") ?? "", IsOwn = IsTrue(x, "own"),
                    PromptHintRecipe = Json.Text(x, "prompt_hint_recipe") ?? Json.Text(x, "prompt_hint") ?? "",
                };
                if (Json.Field(x, "sampler") is JsonElement sa && sa.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement s in sa.EnumerateArray())
                        r.Sampler.Add(new CatalogSampler
                        {
                            Workflow = Json.Text(s, "workflow") ?? "workflow.json", Id = Json.Text(s, "id") ?? "", NodeType = Json.Text(s, "type") ?? "",
                            Title = Json.Text(s, "title") ?? "", Values = Values(Json.Field(s, "values")), Local = Values(Json.Field(s, "local")),
                        });
                d.Recipes.Add(r);
            }

        if (Json.Field(w, "files") is JsonElement df && df.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty x in df.EnumerateObject())
            {
                JsonElement v = x.Value;
                d.Files[x.Name] = new CatalogFile
                {
                    Key = x.Name, Folder = Json.Text(v, "folder") ?? "", FileName = Json.Text(v, "file") ?? "", FullPath = Json.Text(v, "path") ?? "",
                    Url = Json.Text(v, "url"), Page = Json.Text(v, "page"), License = Json.Text(v, "license"), Sha256 = Json.Text(v, "sha256"),
                    Purpose = Json.Text(v, "purpose"),
                    Exists = IsTrue(v, "exists"), Size = (long)(Json.Number(v, "size") ?? 0),
                    Recipes = Json.Items(v, "recipes").ToList(), Characters = Json.Items(v, "characters").ToList(), Extras = Json.Items(v, "extras").ToList(),
                };
            }

        if (Json.Field(w, "characters") is JsonElement fg && fg.ValueKind == JsonValueKind.Array)
            foreach (JsonElement x in fg.EnumerateArray())
            {
                var f = new CatalogCharacter
                {
                    Name = Json.Text(x, "name") ?? "?", Folder = Json.Text(x, "folder") ?? "", Label = Json.Text(x, "display_name") ?? "",
                    Reference = Json.Text(x, "reference"),
                };
                if (Json.Field(x, "loras") is JsonElement lo && lo.ValueKind == JsonValueKind.Object)
                    foreach (JsonProperty l in lo.EnumerateObject())
                        f.Loras.Add(new CatalogLora
                        {
                            Family = l.Name, FileName = Json.Text(l.Value, "file") ?? "", Trigger = Json.Text(l.Value, "trigger") ?? "",
                            Strength = Json.Number(l.Value, "strength") ?? 1, Exists = IsTrue(l.Value, "exists"),
                            Key = Json.Text(l.Value, "key") ?? "", Source = Json.Text(l.Value, "_source") ?? "",
                        });
                d.Characters.Add(f);
            }

        if (Json.Field(w, "extras") is JsonElement ex && ex.ValueKind == JsonValueKind.Array)
            foreach (JsonElement x in ex.EnumerateArray())
            {
                var e = new CatalogExtra
                {
                    Name = Json.Text(x, "name") ?? "?", Folder = Json.Text(x, "folder") ?? "", Label = Json.Text(x, "display_name") ?? "",
                    Kind = Json.Text(x, "kind") ?? "other",
                };
                if (Json.Field(x, "loras") is JsonElement lo && lo.ValueKind == JsonValueKind.Object)
                    foreach (JsonProperty l in lo.EnumerateObject())
                        e.Loras.Add(new CatalogLora
                        {
                            Family = l.Name, FileName = Json.Text(l.Value, "file") ?? "", Trigger = Json.Text(l.Value, "trigger") ?? "",
                            Strength = Json.Number(l.Value, "strength") ?? 0.8, Exists = IsTrue(l.Value, "exists"),
                            Key = Json.Text(l.Value, "key") ?? "", Source = Json.Text(l.Value, "_source") ?? "",
                        });
                d.Extras.Add(e);
            }
        if (Json.Field(w, "extra_kinds") is JsonElement ea && ea.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty x in ea.EnumerateObject()) d.ExtraKinds[x.Name] = x.Value.GetString() ?? x.Name;
        return d;
    }

    // ------------------------------------------------------------------ Rezept-Anpassungen (recipes.local.json)

    /// <summary>
    /// Anpassungen eines Rezepts speichern: nur, was vom Rezept abweicht. aus/standard null = wie im Rezept.
    /// knoten: (workflow, id) → eigene Werte (leer = keine).
    /// </summary>
    public static void SaveOverride(string recipe, bool disabled, bool? isDefault, Dictionary<(string Workflow, string Id), Dictionary<string, object>> nodes,
                                          List<(string Name, string Extra, double? Strength)>? styles = null, string? defaultStyle = null, bool defaultStyleLikeRecipe = true,
                                          string? promptHint = null)
    {
        JsonObject all = ReadLocal();
        var old = all[recipe] as JsonObject;
        var e = new JsonObject();
        if (disabled) e["disabled"] = true;
        if (isDefault is bool st) e["default"] = st;
        if (styles != null)
        {
            if (styles.Count > 0)
            {
                var so = new JsonObject();
                foreach (var (n, x, sta) in styles)
                {
                    var o = new JsonObject { ["extra"] = x };
                    if (sta is double d) o["strength"] = Math.Round(d, 2);
                    so[n] = o;
                }
                e["styles"] = so;
            }
        }
        else if (old?["styles"] is JsonNode previous) e["styles"] = previous.DeepClone();
        if (!defaultStyleLikeRecipe) e["default_style"] = defaultStyle ?? "";
        else if (styles == null && old?["default_style"] is JsonNode bs) e["default_style"] = bs.DeepClone();
        // eigener Prompt-Hinweis (null = der aus recipe.json)
        if (promptHint != null) e["prompt_hint"] = promptHint;
        var k = new JsonObject();
        foreach (var groupName in nodes.Where(x => x.Value.Count > 0).GroupBy(x => x.Key.Workflow))
        {
            var wf = new JsonObject();
            foreach (var ((_, id), values) in groupName)
            {
                var o = new JsonObject();
                foreach (var (name, val) in values)
                    o[name] = val switch
                    {
                        double dz when name == "steps" => JsonValue.Create((int)Math.Round(dz)),
                        double dz => JsonValue.Create(Math.Round(dz, 3)),
                        _ => JsonValue.Create(val.ToString()),
                    };
                wf[id] = o;
            }
            k[groupName.Key] = wf;
        }
        if (k.Count > 0) e["nodes"] = k;
        if (e.Count > 0) all[recipe] = e; else all.Remove(recipe);
        WriteLocal(all);
    }

    /// <summary>Standard eines Bereichs auf dieses Rezept setzen: bei den anderen des Bereichs aus (nur wo nötig).</summary>
    public static void DefaultExclusive(CatalogData data, CatalogRecipe updated)
    {
        JsonObject all = ReadLocal();
        foreach (CatalogRecipe r in data.Recipes.Where(r => r.Area == updated.Area && r.Name != updated.Name))
        {
            var e = all[r.Name] as JsonObject ?? new JsonObject();
            if (r.DefaultRecipe) e["default"] = false; else e.Remove("default");
            if (e.Count > 0) all[r.Name] = e; else all.Remove(r.Name);
        }
        WriteLocal(all);
    }

    private static JsonObject ReadLocal()
    {
        try
        {
            if (File.Exists(LocalFile) && JsonNode.Parse(File.ReadAllText(LocalFile)) is JsonObject o) return o;
        }
        catch { }
        return new JsonObject();
    }

    private static void WriteLocal(JsonObject all)
    {
        if (all.Count == 0) { if (File.Exists(LocalFile)) File.Delete(LocalFile); return; }
        File.WriteAllText(LocalFile, all.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
                          new UTF8Encoding(false));
    }

    // ------------------------------------------------------------------ Figuren (character.json) und Extras (extra.json)

    /// <summary>Geschlecht einer Figur (character.json "gender"): daraus setzt der Bild-MCP 1girl, 1boy, 2girls …</summary>
    public static readonly (string Key, string Label)[] Genders = { ("female", Lang.T("images.female")), ("male", Lang.T("images.male")), ("other", Lang.T("images.otherGender")) };

    public static JsonObject ReadCharacter(CatalogCharacter f) => ReadJson(f.FileName);
    public static void WriteCharacter(CatalogCharacter f, JsonObject json) => WriteJson(f.FileName, json);

    /// <summary>Bild einer Figur wie im Chat (comfy_mcp.py character_image): reference.* im Figur-Ordner, sonst die
    /// gespeicherte Civitai-Vorschau (preview.* mit nsfwLevel in preview.json), sonst beim Bild-MCP abrufen (lädt von
    /// Civitai). WebP liest Windows nicht selbst: das liefert der Bild-MCP als JPEG. NsfwLevel wie bei Civitai
    /// (1 jugendfrei, 4 freizügig, 8+ explizit); null = kein Bild.</summary>
    public static async Task<(byte[] Data, int NsfwLevel)?> CharacterImageAsync(CatalogCharacter f, ImageMcp mcp, CancellationToken ct)
    {
        string[] readable = { ".png", ".jpg", ".jpeg" };
        string? Find(string stem) => readable.Select(e => Path.Combine(f.Folder, stem + e)).FirstOrDefault(File.Exists);
        try
        {
            if (Find("reference") is string reference)
                return (await File.ReadAllBytesAsync(reference, ct), 1);
            if (Find("preview") is string preview)
            {
                int level = 1;
                string meta = Path.Combine(f.Folder, "preview.json");
                if (File.Exists(meta))
                    try
                    {
                        using JsonDocument d = JsonDocument.Parse(await File.ReadAllTextAsync(meta, ct));
                        if (Json.Number(d.RootElement, "nsfwLevel") is double n) level = (int)n;
                    }
                    catch (JsonException) { }
                return (await File.ReadAllBytesAsync(preview, ct), level);
            }
        }
        catch (IOException) { }
        return await mcp.CharacterImageAsync(f.Name, ct);
    }

    public static JsonObject ReadJson(string file) =>
        JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new Exception(file + Lang.T("images.isNotAJson"));

    /// <summary>JSON schreiben (vorher .bak) – unbekannte Felder (z. B. _quelle) bleiben erhalten.</summary>
    public static void WriteJson(string file, JsonObject json)
    {
        if (File.Exists(file)) File.Copy(file, file + ".bak", true);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
                          new UTF8Encoding(false));
    }

    public static string ExtraFolder => Path.Combine(Paths.Mcp, "extras");
    public static string CharacterFolder => Path.Combine(Paths.Mcp, "characters");

    /// <summary>
    /// Civitai-Modell als Extra (kind = style, clothing …) oder als Figur (kind = "character") anlegen: je gewählter Version die
    /// LoRA-Datei laden (SHA256 geprüft, schon vorhandene werden nicht neu geladen) und extra.json bzw. character.json schreiben.
    /// Gibt es das Extra/die Figur schon, kommen nur die Familien dazu. Die Civitai-Adresse der Version wird als _quelle gemerkt.
    /// </summary>
    public static async Task<string> CreateFromCivitaiAsync(CivitaiModel m, List<CivitaiVersion> versions, string kind, string name, string modelsFolder,
                                                          IProgress<(string Text, long Read, long Total)> progress, CancellationToken ct)
    {
        bool character = kind == "character";
        string sub = character ? "characters" : "extras";
        string json = Path.Combine(character ? CharacterFolder : ExtraFolder, name, character ? "character.json" : "extra.json");
        JsonObject o = File.Exists(json) ? ReadJson(json) : new JsonObject();
        o["name"] ??= name;
        o["display_name"] ??= m.Name;
        if (character)
        {
            o["aliases"] ??= new JsonArray();
            o["adult"] ??= false;
            o["gender"] ??= "female";
            o["description"] ??= versions.SelectMany(v => v.Trigger).FirstOrDefault() ?? "";
            o["outfits"] ??= new JsonObject();
        }
        else
        {
            o["kind"] = kind;
            o["description"] ??= m.Name;
        }
        var loras = o["loras"] as JsonObject ?? new JsonObject();
        o["loras"] = loras;
        string target = Path.Combine(modelsFolder, "loras", sub);
        foreach (CivitaiVersion v in versions)
        {
            CivitaiFile? d = v.FileName;
            string? fam = v.Family;
            if (d == null || fam == null) continue;
            string path = Path.Combine(target, d.Name);
            if (!File.Exists(path))
            {
                var p = new Progress<(long Read, long Total)>(x => progress.Report((Lang.T("images.loadingFamily", d.Name, fam), x.Read, x.Total)));
                await DownloadUrlAsync(d.Url, modelsFolder, Path.Combine("loras", sub), d.Name, p, ct, d.Sha256);
            }
            loras[fam] = new JsonObject
            {
                ["file"] = sub + Path.DirectorySeparatorChar + d.Name,
                ["strength"] = character ? 0.9 : 0.8,
                ["trigger"] = string.Join(", ", v.Trigger.Take(3)),
                ["_source"] = $"https://civitai.com/models/{m.Id}?modelVersionId={v.Id}",
            };
        }
        WriteJson(json, o);
        return json;
    }

    // ------------------------------------------------------------------ Rezept kopieren

    /// <summary>
    /// Rezept-Ordner kopieren (recipe.json + Workflows) als eigenes Rezept: neuer Name/Titel/Zweck, nicht Standard,
    /// ungetestet, ohne Aliase. Mit anpassungen: eigene Sampler-Werte, Stile und Standard-Stil werden fest übernommen.
    /// </summary>
    public static string CopyRecipe(CatalogRecipe r, string updated, string title, string usage, bool overrides)
    {
        string target = Path.Combine(Path.GetDirectoryName(r.Folder)!, updated);
        if (Directory.Exists(target)) throw new Exception(Lang.T("images.aRecipe0Already", updated));
        Directory.CreateDirectory(target);
        foreach (string f in Directory.GetFiles(r.Folder)) File.Copy(f, Path.Combine(target, Path.GetFileName(f)));
        JsonObject sb = ReadJson(Path.Combine(target, "recipe.json"));
        sb["name"] = updated;
        sb["title"] = title;
        sb["usage"] = usage;
        sb["status"] = "untested";
        sb["_own"] = true;
        foreach (string k in new[] { "default", "aliases", "old_names", "title_en", "usage_en" }) sb.Remove(k);   // eigener Titel gilt für beide Sprachen
        if (overrides && ReadLocal()[r.Name] is JsonObject loc)
        {
            if (loc["styles"] is JsonObject st)
            {
                var styles = sb["styles"] as JsonObject ?? new JsonObject();
                foreach (var (k, v) in st) styles[k] = v?.DeepClone();
                sb["styles"] = styles;
            }
            if (loc["prompt_hint"] is JsonNode ph && ph.ToString().Length > 0) sb["prompt_hint"] = ph.ToString();
            if (loc["default_style"] is JsonNode ss) { if (ss.ToString().Length > 0) sb["default_style"] = ss.ToString(); else sb.Remove("default_style"); }
            if (loc["nodes"] is JsonObject kn)
                foreach (var (wfName, nodes) in kn)
                {
                    string wfFile = Path.Combine(target, wfName);
                    if (!File.Exists(wfFile) || nodes is not JsonObject ko) continue;
                    JsonObject wf = ReadJson(wfFile);
                    foreach (var (id, values) in ko)
                        if (wf[id]?["inputs"] is JsonObject inp && values is JsonObject pos)
                            foreach (var (fieldControl, val) in pos)
                                if (inp.ContainsKey(fieldControl)) inp[fieldControl] = val?.DeepClone();
                    WriteJson(wfFile, wf);
                    File.Delete(wfFile + ".bak");
                }
        }
        WriteJson(Path.Combine(target, "recipe.json"), sb);
        File.Delete(Path.Combine(target, "recipe.json.bak"));
        return target;
    }

    // ------------------------------------------------------------------ Laden per Adresse

    /// <summary>Hugging-Face-Seite (…/blob/…) → Download (…/resolve/…); Civitai-Modellseite → API-Download der Version.</summary>
    public static string DownloadUrl(string url)
    {
        url = url.Trim();
        if (url.Contains("huggingface.co") && url.Contains("/blob/")) url = url.Replace("/blob/", "/resolve/");
        Match c = Regex.Match(url, @"civitai\.com/models/\d+.*?[?&]modelVersionId=(\d+)");
        if (c.Success) return "https://civitai.com/api/download/models/" + c.Groups[1].Value;
        return url;
    }

    /// <summary>
    /// Datei von einer Adresse nach models\&lt;ordner&gt; laden (erst .part). Name aus dem Feld, sonst aus der Antwort
    /// (Content-Disposition) bzw. der Adresse. Gibt den Zielpfad zurück.
    /// </summary>
    public static async Task<string> DownloadUrlAsync(string url, string modelsFolder, string folder, string? name,
                                                   IProgress<(long Read, long Total)> progress, CancellationToken ct, string? sha256 = null)
    {
        url = DownloadUrl(url);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        string? token = url.Contains("huggingface.co") ? EnvVar("HF_TOKEN") : url.Contains("civitai.com") ? EnvVar("CIVITAI_TOKEN") : null;
        if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage r = await LlamaModels.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if ((int)r.StatusCode is 401 or 403)
            throw new Exception(Lang.T("images.downloadRequiresALogin") + (url.Contains("civitai") ? "CIVITAI_TOKEN" : "HF_TOKEN") + Lang.T("images.asEnvironmentVariable"));
        r.EnsureSuccessStatusCode();
        if (r.Content.Headers.ContentType?.MediaType is "text/html")
            throw new Exception(Lang.T("images.theAddressReturnsA"));
        name = string.IsNullOrWhiteSpace(name)
            ? r.Content.Headers.ContentDisposition?.FileNameStar ?? r.Content.Headers.ContentDisposition?.FileName?.Trim('"')
              ?? Uri.UnescapeDataString(Path.GetFileName(r.RequestMessage?.RequestUri?.AbsolutePath ?? url))
            : name.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new Exception(Lang.T("images.notAValidFile") + name);
        string target = Path.Combine(modelsFolder, folder, name);
        if (File.Exists(target)) throw new Exception(Path.Combine(folder, name) + Lang.T("images.alreadyExists"));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        long total = r.Content.Headers.ContentLength ?? 0;
        string part = target + ".part";
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        await using (Stream source = await r.Content.ReadAsStreamAsync(ct))
        await using (FileStream fs = File.Create(part))
        {
            var buffer = new byte[1 << 20];
            long readBytes = 0, latest = 0;
            int n;
            while ((n = await source.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                sha.AppendData(buffer, 0, n);
                readBytes += n;
                if (readBytes - latest > (16 << 20)) { latest = readBytes; progress.Report((readBytes, total)); }
            }
            progress.Report((readBytes, total));
        }
        string actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        if (sha256 != null && !string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(part);
            throw new Exception(Lang.T("images.0ChecksumDoesNot", name));
        }
        File.Move(part, target, true);
        return target;
    }

    /// <summary>SHA256 einer Datei (für „Prüfen“).</summary>
    public static async Task<string> Sha256Async(string path, IProgress<(long Read, long Total)> progress, CancellationToken ct)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        var buffer = new byte[4 << 20];
        long readBytes = 0, latest = 0, total = fs.Length;
        int n;
        while ((n = await fs.ReadAsync(buffer, ct)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            readBytes += n;
            if (readBytes - latest > (64 << 20)) { latest = readBytes; progress.Report((readBytes, total)); }
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static string? EnvVar(string name) => AccessKeys.Read(name);

    public static string Number(object o) => o is double d ? d.ToString(d % 1 == 0 ? "0" : "0.###", CultureInfo.InvariantCulture) : o.ToString() ?? "";
}
