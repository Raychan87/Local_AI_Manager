using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Eine LoRA-Datei (GGUF) auf Hugging Face; Header = ihr Dateikopf (Architektur, Schichten, Breite).</summary>
internal sealed record LoraFile(string Repo, string Path, long Size, long Downloads, GgufInfo Header)
{
    /// <summary>Ablage relativ zum Modellordner.</summary>
    public string Target => Lora.RelPath(Repo, Path);
    public string Label => Lora.Label(Target);
    public bool Present => File.Exists(LlamaModels.Full(Target)) && new FileInfo(LlamaModels.Full(Target)).Length == Size;
}

/// <summary>
/// LoRAs für llama.cpp-Modelle: kleine Zusatzdateien, die beim Start auf das Modell gelegt werden (--lora). Nur GGUF; eine
/// LoRA passt nur zu ihrem Grundmodell. Ablage: Data\Models\llama.cpp\lora\&lt;Anbieter&gt;--&lt;Repo&gt;\&lt;Datei&gt;.gguf.
/// </summary>
internal static class Lora
{
    private const string Folder = "lora";

    /// <summary>Ablagepfad; Leerzeichen, Komma und Doppelpunkt werden ersetzt (Komma und Doppelpunkt trennen bei --lora-scaled).</summary>
    public static string RelPath(string repo, string path) =>
        Folder + "/" + Regex.Replace(repo.Replace("/", "--") + "/" + path, @"[^A-Za-z0-9_./+-]", "_");

    /// <summary>Kurzname: Dateiname, bei nichtssagenden Namen („adapter.gguf“) der des Repos.</summary>
    public static string Label(string rel)
    {
        string name = System.IO.Path.GetFileNameWithoutExtension(rel);
        string[] parts = rel.Split('/');
        return Regex.IsMatch(name, @"^(adapter|lora|model|adapter_model)([-_.]?(f16|f32|bf16|q8_0))?$", RegexOptions.IgnoreCase)
               && parts.Length > 2 && parts[0] == Folder ? Regex.Replace(parts[1], "^.*?--", "") : name;
    }

    /// <summary>Anzeige in der Auswahl: Kurzname zuerst, dahinter die Herkunft. Andere Texte („keine“) bleiben.</summary>
    public static string ItemText(string rel)
    {
        string[] parts = rel.Split('/');
        if (!rel.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) return rel;
        return Label(rel) + (parts.Length > 2 && parts[0] == Folder ? "  ·  " + parts[1].Replace("--", "/") : "");
    }

    /// <summary>LoRA-Dateien im Modellordner, relativ.</summary>
    public static List<string> Files() => LlamaModels.AllFiles().Where(IsLora).ToList();

    public static bool IsLora(string rel) => Gguf.Read(LlamaModels.Full(rel))?.IsLora == true;

    /// <summary>
    /// Passt die LoRA zum Modell? llama.cpp verlangt gleiche Architektur und gleich große Gewichte, sonst startet es nicht.
    /// null = nicht feststellbar.
    /// </summary>
    public static bool? Fits(GgufInfo lora, GgufInfo? model)
    {
        if (model == null || lora.Architecture.Length == 0) return null;
        if (!string.Equals(lora.Architecture, model.Architecture, StringComparison.OrdinalIgnoreCase)) return false;
        if (model.Layers > 0 && lora.LoraLayers > model.Layers) return false;
        if (lora.LoraEmbedding == 0 || model.Embedding == 0) return null;
        return lora.LoraEmbedding == model.Embedding;
    }

    // ------------------------------------------------------------------ Suche auf Hugging Face

    /// <summary>Repo des Modells und seine Grundmodelle („Qwen/Qwen4-35B-A3B“), vom nächsten zum ursprünglichen.</summary>
    public static async Task<List<string>> BaseModelsAsync(string? origin, CancellationToken ct)
    {
        var list = new List<string>();
        for (string? id = origin; id != null && list.Count < 5 && !list.Contains(id, StringComparer.OrdinalIgnoreCase);)
        {
            list.Add(id);
            try { id = (await HuggingFace.InfoAsync(id, ct)).Base; }
            catch (Exception) when (!ct.IsCancellationRequested) { break; }   // Repo gelöscht oder geschützt: Kette endet hier
        }
        return list;
    }

    /// <summary>
    /// LoRA-Dateien suchen. Ohne Suchtext: alles, was auf Hugging Face als LoRA zu den Grundmodellen eingetragen ist. Viele
    /// solche Repos enthalten nur fertig zusammengerechnete Modelle – deshalb entscheidet der Kopf jeder Datei.
    /// </summary>
    public static async Task<List<LoraFile>> SearchAsync(string text, IReadOnlyList<string> baseModels, GgufInfo? model,
                                                        IProgress<(int Done, int All)> progress, CancellationToken ct)
    {
        List<HfModel> repos;
        text = text.Trim();
        if (text.Contains('/') && LlamaModels.RepoFrom(text) is string repo) repos = new() { new HfModel { Id = repo } };
        else
        {
            string search = text.Length > 0 ? $"&search={Uri.EscapeDataString(text)}" : "";
            const string url = "https://huggingface.co/api/models?filter=gguf&sort=downloads&direction=-1&limit=30&expand[]=downloads";
            var urls = baseModels.Select(b => $"{url}&filter={Uri.EscapeDataString("base_model:adapter:" + b)}{search}").ToList();
            if (text.Length > 0 || urls.Count == 0) urls.Add($"{url}&filter=lora{search}");
            List<HfModel>[] found = await Task.WhenAll(urls.Select(u => HuggingFace.QueryAsync(u, ct)));
            repos = found.SelectMany(x => x).DistinctBy(m => m.Id).OrderByDescending(m => m.Downloads).Take(40).ToList();
        }

        int done = 0;
        using var limit = new SemaphoreSlim(6);
        List<LoraFile>[] files = await Task.WhenAll(repos.Select(async m =>
        {
            await limit.WaitAsync(ct);
            try { return await RepoFilesAsync(m, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && repos.Count > 1)
            {
                ManagerLog.Write($"LoRA-Suche: {m.Id} nicht lesbar: {ex.Message}");
                return new List<LoraFile>();
            }
            finally
            {
                limit.Release();
                progress.Report((Interlocked.Increment(ref done), repos.Count));
            }
        }));
        // passende zuerst, dann unbekannte
        return files.SelectMany(x => x).OrderBy(f => Fits(f.Header, model) switch { true => 0, null => 1, _ => 2 })
                    .ThenByDescending(f => f.Downloads).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>LoRA-Dateien eines Repos (höchstens 8). Sind die drei wahrscheinlichsten Dateien keine, gilt das Repo als leer.</summary>
    private static async Task<List<LoraFile>> RepoFilesAsync(HfModel m, CancellationToken ct)
    {
        (List<GgufVariant> models, _) = await LlamaModels.FilesAsync(m.Id, ct);
        var candidates = models.Where(v => v.FilePaths.Count == 1)
            .OrderBy(v => Regex.IsMatch(v.FirstFile, "lora|adapter", RegexOptions.IgnoreCase) ? 0 : 1).ThenBy(v => v.Size).ToList();
        var list = new List<LoraFile>();
        int misses = 0;
        foreach (GgufVariant v in candidates)
        {
            if (list.Count >= 8 || misses >= 3) break;
            string path = v.FilePaths[0];
            if (!await IsAdapterAsync(m.Id, path, ct)) { misses++; continue; }
            GgufInfo header = await HuggingFace.HeaderAsync(m.Id, path, v.Size, v.Size, ct);
            if (header.IsLora) list.Add(new LoraFile(m.Id, path, v.Size, m.Downloads, header));
        }
        return list;
    }

    /// <summary>Nur die ersten 4 KiB lesen: dort steht general.type – ganze Modelle haben danach mehrere MB Wortschatz.</summary>
    private static async Task<bool> IsAdapterAsync(string repo, string path, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://huggingface.co/{repo}/resolve/main/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}");
        request.Headers.Range = new RangeHeaderValue(0, 4095);
        using HttpResponseMessage r = await LlamaModels.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if ((int)r.StatusCode is 401 or 403) throw HuggingFace.AccessDenied(r, repo);
        r.EnsureSuccessStatusCode();
        await using Stream s = await r.Content.ReadAsStreamAsync(cts.Token);
        var head = new byte[4096];
        int n = await s.ReadAtLeastAsync(head, head.Length, false, cts.Token);
        // Text im Kopf: Länge (8 Byte), Name, Typ (4 Byte), Länge (8 Byte), Wert
        return Regex.IsMatch(Encoding.Latin1.GetString(head, 0, n), @"general\.type.{12}adapter|adapter\.type", RegexOptions.Singleline);
    }

    // ------------------------------------------------------------------ Laden und eintragen

    public static Task LoadAsync(LoraFile f, IProgress<(string Text, double Share)> progress, CancellationToken ct) =>
        LlamaModels.LoadAsync(f.Repo, new[] { f.Path }, _ => Paths.Native(f.Target), progress, ct);

    /// <summary>
    /// Eigener Eintrag „Modell + LoRA“: Kopie des Modells (wie ein Alias) mit der LoRA, damit sich beide vergleichen lassen.
    /// Die Modelldatei wird nicht kopiert. Gibt die ID zurück.
    /// </summary>
    public static string AddEntry(string modelId, string rel)
    {
        List<string> block = ConfigFile.Block(modelId) ?? throw new Exception(Lang.T("core.model0IsNot", modelId));
        string baseId = ModelBlock.AliasOf(block) ?? modelId;
        string id = ConfigFile.FreeId(baseId + "-" + Label(rel), ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig)));
        LlamaSettings e = LlamaSettings.FromBlock(block);
        e.Name = ModelBlock.WithoutPrefix(e.Name) + " + " + Label(rel);
        e.LoraPath = "${modelle}/" + rel;
        e.LoraScale = 1;
        ConfigFile.InsertAfter(modelId, id, e.ApplyBlock(ModelBlock.AliasBlock(block, baseId, id, e.Name)));
        return id;
    }
}
