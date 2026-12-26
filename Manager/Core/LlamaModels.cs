using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Eine wählbare GGUF-Variante (bei großen Modellen mehrere Teile "-00001-of-00003").</summary>
internal sealed record GgufVariant(string Label, List<string> FilePaths, long Size, long FirstSize)
{
    public string FirstFile => Path.GetFileName(FilePaths[0]);
    /// <summary>Kurzname der Quantisierung, z. B. "Q4_K_M" oder "UD-IQ3_XXS".</summary>
    public string Quant => System.Text.RegularExpressions.Regex.Match(Label, @"(?i)(UD-)?(I?Q\d[\w]*|BF16|F16|F32|MXFP4\w*)$") is { Success: true } m ? m.Value : Label;
    public override string ToString() => $"{Label}   ({Size / 1e9:0.0} GB{(FilePaths.Count > 1 ? Lang.T("models.partsSuffix", FilePaths.Count) : "")})";
}

/// <summary>
/// llama.cpp-Modelle hinzufügen: GGUF von Hugging Face laden oder vorhandene Datei aus Data\Models\llama.cpp nehmen,
/// dann als Modell in config.yaml eintragen (markierter Abschnitt, Gruppe gpu bzw. cpu).
/// Ablage (Entscheidung des Nutzers 08.12.2026): je Modell ein Ordner, darin Modell (auch alle Teile) und mmproj:
/// Data\Models\llama.cpp\&lt;Modell&gt;\&lt;Datei&gt;.gguf. In config.yaml: ${modelle}/&lt;Modell&gt;/&lt;Datei&gt;.gguf.
/// „Datei“ heißt in dieser Klasse immer der Pfad relativ zum Modellordner, mit / getrennt (z. B. „x.Q4_K_M/x.Q4_K_M.gguf“).
/// </summary>
internal static class LlamaModels
{
    public const string Marker = "  # --- vom Local AI Manager hinzugefügt (llama.cpp-Modelle) – darf angepasst werden ---";

    /// <summary>Wert des Makros „modelle“ für neue Installationen und nach dem Umzug.</summary>
    public const string MacroValue = "Data/Models/llama.cpp";

    private static (DateTime Stamp, string Folder) folderCache = (DateTime.MinValue, "");

    /// <summary>
    /// Ordner der GGUF-Modelle: Makro „modelle“ aus config.yaml (so findet auch llama-swap die Dateien), sonst
    /// Data\Models\llama.cpp. Wird gemerkt, bis sich config.yaml ändert.
    /// </summary>
    public static string ModelFolder
    {
        get
        {
            DateTime stamp = File.Exists(Paths.SwapConfig) ? File.GetLastWriteTimeUtc(Paths.SwapConfig) : DateTime.MinValue;
            if (stamp == folderCache.Stamp && folderCache.Folder.Length > 0) return folderCache.Folder;
            string value = MacroInConfig() ?? MacroValue;
            string folder = Path.IsPathRooted(Paths.Native(value)) ? Paths.Native(value) : Path.GetFullPath(Path.Combine(Paths.Root, Paths.Native(value)));
            folderCache = (stamp, folder);
            return folder;
        }
    }

    /// <summary>Wert des Makros „modelle“ in config.yaml, null = nicht vorhanden.</summary>
    public static string? MacroInConfig()
    {
        try
        {
            if (!File.Exists(Paths.SwapConfig)) return null;
            return File.ReadLines(Paths.SwapConfig).Select(z => Regex.Match(z, "^\\s+\"?modelle\"?\\s*:\\s*(.+?)\\s*$"))
                       .FirstOrDefault(m => m.Success)?.Groups[1].Value.Trim('"');
        }
        catch { return null; }
    }

    /// <summary>Ordnername für ein Modell: Dateiname ohne .gguf und ohne Teilnummer („-00001-of-00003“).</summary>
    public static string FolderOf(string file) => SuggestId(Path.GetFileName(file));

    /// <summary>Ablagepfad einer frisch geladenen Datei: „&lt;Modell&gt;/&lt;Dateiname&gt;“ (Modell = Ordner der Hauptdatei).</summary>
    public static string RelPath(string mainFile, string? file = null) => FolderOf(mainFile) + "/" + Path.GetFileName(file ?? mainFile);

    /// <summary>Datei auf der Platte zu einem Pfad relativ zum Modellordner.</summary>
    public static string Full(string rel) => Path.Combine(ModelFolder, Paths.Native(rel));

    /// <summary>Pfad relativ zum Modellordner (mit /) zu einer Datei darin.</summary>
    public static string Rel(string fullPath) => Path.GetRelativePath(ModelFolder, fullPath).Replace('\\', '/');

    /// <summary>Pfad aus cmd (${modelle}/a/b.gguf) als Pfad relativ zum Modellordner; andere Pfade: nur der Dateiname.</summary>
    public static string RelOfCmd(string cmdPath)
    {
        string p = cmdPath.Trim('"').Replace('\\', '/');
        return p.StartsWith("${modelle}/", StringComparison.Ordinal) ? p["${modelle}/".Length..] : Path.GetFileName(Paths.Native(p));
    }

    /// <summary>Passende mmproj zu einem Modell: im selben Ordner, sonst mit gleichem Namensanfang (alte Ablage).</summary>
    public static string? MatchingMmproj(string file)
    {
        string dir = Path.GetDirectoryName(Paths.Native(file))?.Replace('\\', '/') ?? "";
        List<string> all = MmprojFiles();
        return all.FirstOrDefault(f => dir.Length > 0 && f.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(f => Path.GetFileName(f).StartsWith(SuggestId(file), StringComparison.OrdinalIgnoreCase));
    }

    private static readonly HttpClient http = Create();
    public static HttpClient Http => http;

    private static HttpClient Create()
    {
        var h = new HttpClient(new TokenHandler(new SocketsHttpHandler())) { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Local_AI_Manager", "1.0"));
        return h;
    }

    /// <summary>
    /// Anmeldung je Dienst, bei jeder Anfrage frisch gelesen (im Manager geänderte Schlüssel gelten sofort):
    /// huggingface.co bekommt HF_TOKEN, civitai.com CIVITAI_TOKEN – nie ein Token an einen anderen Server.
    /// </summary>
    private sealed class TokenHandler : DelegatingHandler
    {
        public TokenHandler(HttpMessageHandler inner) : base(inner) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            string host = r.RequestUri?.Host ?? "";
            string? token = host.EndsWith("huggingface.co", StringComparison.OrdinalIgnoreCase) ? AccessKeys.Read("HF_TOKEN")
                          : host.EndsWith("civitai.com", StringComparison.OrdinalIgnoreCase) ? AccessKeys.Read("CIVITAI_TOKEN") : null;
            if (token != null && r.Headers.Authorization == null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return base.SendAsync(r, ct);
        }
    }

    /// <summary>"unsloth/Qwen3-8B-GGUF" oder eine Adresse (huggingface.co, hf.co) → "besitzer/repo".</summary>
    public static string? RepoFrom(string input)
    {
        Match m = Regex.Match(input.Trim(), @"(?:(?:www\.)?(?:huggingface\.co|hf\.co)/)?([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)");
        return m.Success ? m.Groups[1].Value.TrimEnd('.') : null;
    }

    /// <summary>GGUF-Dateien des Repos: Modell-Varianten (Teile zusammengefasst) und Bild-Projektoren (mmproj).</summary>
    public static async Task<(List<GgufVariant> Models, List<GgufVariant> Mmproj)> FilesAsync(string repo, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using HttpResponseMessage r = await http.GetAsync($"https://huggingface.co/api/models/{repo}/tree/main?recursive=true", cts.Token);
        if ((int)r.StatusCode is 401 or 403) throw HuggingFace.AccessDenied(r, repo);
        if ((int)r.StatusCode == 404) throw new Exception(Lang.T("models.repo0NotFound", repo));
        r.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(cts.Token));

        var files = new List<(string FullPath, long Size)>();
        foreach (JsonElement e in doc.RootElement.EnumerateArray())
        {
            string? path = Json.Text(e, "path");
            if (Json.Text(e, "type") != "file" || path == null || !path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;
            double size = (Json.Field(e, "lfs") is JsonElement lfs ? Json.Number(lfs, "size") : null) ?? Json.Number(e, "size") ?? 0;
            files.Add((path, (long)size));
        }

        var models2 = new List<GgufVariant>();
        var mmproj = new List<GgufVariant>();
        foreach (var groupName in files.GroupBy(d => Regex.Replace(d.FullPath, @"-\d{5}-of-\d{5}(\.gguf)$", "$1", RegexOptions.IgnoreCase)))
        {
            var parts = groupName.OrderBy(d => d.FullPath).ToList();
            string label = Path.GetFileNameWithoutExtension(groupName.Key);
            if (groupName.Key.Contains('/')) label = groupName.Key[..groupName.Key.LastIndexOf('/')] + "/" + label;
            var v = new GgufVariant(label, parts.Select(t => t.FullPath).ToList(), parts.Sum(t => t.Size), parts[0].Size);
            (Path.GetFileName(groupName.Key).Contains("mmproj", StringComparison.OrdinalIgnoreCase) ? mmproj : models2).Add(v);
        }
        return (models2.OrderBy(v => v.Size).ToList(), mmproj.OrderBy(v => v.Size).ToList());
    }

    /// <summary>
    /// Dateien nach Data\Models (bzw. folder) laden, erst als .part. Vorhandene Datei gleicher Größe wird übersprungen.
    /// targetName darf Unterordner enthalten; revision = Zweig auf Hugging Face (EXL3: einer je Variante).
    /// </summary>
    public static async Task LoadAsync(string repo, IReadOnlyList<string> paths, Func<string, string> targetName,
                                        IProgress<(string Text, double Share)> progress, CancellationToken ct,
                                        string revision = "main", string? folder = null)
    {
        folder ??= ModelFolder;
        Directory.CreateDirectory(folder);
        for (int i = 0; i < paths.Count; i++)
        {
            string target = Path.Combine(folder, targetName(paths[i]));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string url = $"https://huggingface.co/{repo}/resolve/{Uri.EscapeDataString(revision)}/{string.Join('/', paths[i].Split('/').Select(Uri.EscapeDataString))}";
            using HttpResponseMessage r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)r.StatusCode is 401 or 403) throw HuggingFace.AccessDenied(r, repo);
            r.EnsureSuccessStatusCode();
            long total = r.Content.Headers.ContentLength ?? 0;
            if (total > 0 && File.Exists(target) && new FileInfo(target).Length == total) continue;
            string part = target + ".part";
            await using (Stream source = await r.Content.ReadAsStreamAsync(ct))
            await using (FileStream fs = File.Create(part))
            {
                var buffer = new byte[1 << 20];
                long readBytes = 0, latest = 0;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                    readBytes += n;
                    if (readBytes - latest > (8 << 20) || readBytes == total)
                    {
                        latest = readBytes;
                        double mbs = readBytes / 1e6 / Math.Max(1, clock.Elapsed.TotalSeconds);
                        string partText = paths.Count > 1 ? Lang.T("models.part01", i + 1, paths.Count) : "";
                        double rest = mbs > 0 && total > 0 ? (total - readBytes) / 1e6 / mbs : 0;
                        progress.Report((total > 0
                            ? Lang.T("models.loading010", partText, readBytes / 1e9, total / 1e9, 100 * readBytes / total, mbs, TimeSpan.FromSeconds(rest))
                            : Lang.T("models.loading0102", partText, readBytes / 1e9, mbs),
                            total > 0 ? (i + (double)readBytes / total) / paths.Count : -1));
                    }
                }
            }
            File.Move(part, target, true);
        }
    }

    /// <summary>Pfade hinter -m/--model, -mm/--mmproj und --lora/--lora-scaled (dort mit „:Stärke“) in einem cmd, auch in Anführungszeichen (dann mit Leerzeichen); Rückgabe ohne Anführungszeichen.</summary>
    public static List<string> GgufPaths(string text) =>
        Regex.Matches(text, @"(?<!\S)(?:-m|--model|-mm|--mmproj|--lora|--lora-scaled)\s+(?:""([^""\r\n]+?\.gguf)(?::[^""\r\n]*)?""|([^\s""]+\.gguf))")
             .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToList();

    /// <summary>GGUF-Dateien, die config.yaml schon nutzt (-m / --mmproj / --lora), relativ zum Modellordner.</summary>
    public static HashSet<string> Used()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string path in GgufPaths(File.ReadAllText(Paths.SwapConfig))) names.Add(RelOfCmd(path));
        }
        catch { }
        return names;
    }

    /// <summary>GGUF-Dateien im Modellordner (auch in Unterordnern), relativ und mit / getrennt.</summary>
    public static List<string> AllFiles() =>
        Directory.Exists(ModelFolder)
            ? Directory.GetFiles(ModelFolder, "*.gguf", SearchOption.AllDirectories).Select(Rel).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
            : new();

    /// <summary>GGUF-Dateien im Modellordner, die noch kein Modell nutzt (Zusatzteile, mmproj und LoRAs nicht einzeln).</summary>
    public static List<string> Unused()
    {
        HashSet<string> used = Used();
        return AllFiles()
            .Where(f => !used.Contains(f) && !Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase)
                        && !Regex.IsMatch(f, @"-(?!00001)\d{5}-of-\d{5}\.gguf$", RegexOptions.IgnoreCase) && !Lora.IsLora(f))
            .ToList();
    }

    /// <summary>Vorschlag für die Modell-ID aus dem Dateinamen.</summary>
    public static string SuggestId(string file) =>
        Regex.Replace(Path.GetFileNameWithoutExtension(file), @"-\d{5}-of-\d{5}$", "", RegexOptions.IgnoreCase);

    /// <summary>Neues Modell mit diesen Einstellungen eintragen (Gruppe gpu bzw. cpu). Gibt die ID zurück.</summary>
    public static string AddEntry(string suggestedId, LlamaSettings e, string file, string? origin)
    {
        HashSet<string> ids = ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig));
        string id = ConfigFile.FreeId(suggestedId, ids);
        ConfigFile.Insert(Marker, new[] { (id, e.NewBlock(id, origin, file)) }, e.Placement == Placement.Cpu ? "cpu" : "gpu");
        return id;
    }

    /// <summary>
    /// Vorgaben für ein neues Modell. video: laut Hugging Face; null = aus der mmproj-Datei geschätzt (<see cref="GuessVideo"/>).
    /// </summary>
    public static LlamaSettings Defaults(string file, string? mmproj, bool gpu, int context, bool? video = null) => new()
    {
        ModelPath = "${modelle}/" + file,
        MmprojPath = mmproj == null ? null : "${modelle}/" + mmproj,
        VisionMeta = mmproj != null && !AudioOnly(Full(mmproj)),
        VideoMeta = mmproj != null && !AudioOnly(Full(mmproj)) && (video ?? GuessVideo(Full(mmproj))),
        AudioMeta = mmproj != null && HasAudio(Full(mmproj)),
        Placement = gpu ? Placement.Gpu : Placement.Cpu,
        Context = context,
        CacheK = gpu ? "q8_0" : "f16",
        CacheV = gpu ? "q8_0" : "f16",
        FlashAttn = gpu ? "on" : "auto",
        Threads = gpu ? 0 : Math.Clamp(Environment.ProcessorCount / 2, 2, 16),
        Ttl = gpu ? 1800 : 0,
        More = new List<string>(),
        Name = ModelBlock.WithPrefix("llama.cpp", SuggestId(file).Replace('-', ' ').Replace('_', ' ')),
    };

    /// <summary>
    /// Bild-Projektoren von Modellreihen, die mit Videos trainiert sind (Qwen-VL, GLM-4V, InternVL, MiniCPM-V, Gemma 4). Geschätzt nur,
    /// wenn Hugging Face nichts sagt; llama.cpp zerlegt Videos für jedes Bildmodell, verstanden werden sie aber nur von diesen gut.
    /// </summary>
    private static readonly Regex VideoProjector = new(@"^(qwen[\d.]*_?vl|glm4v|internvl|minicpmv|gemma4u?v)", RegexOptions.IgnoreCase);

    /// <summary>Versteht das Modell wohl Videos? Geschätzt am Projektor der mmproj-Datei (Datei fehlt → nein).</summary>
    public static bool GuessVideo(string? mmprojFile) =>
        mmprojFile != null && File.Exists(mmprojFile) && Gguf.Read(mmprojFile) is { HasImage: true, Projector: string p } && VideoProjector.IsMatch(p);

    /// <summary>Versteht das Modell Ton? Laut mmproj-Datei (clip.has_audio_encoder; Datei fehlt → nein).</summary>
    public static bool HasAudio(string? mmprojFile) =>
        mmprojFile != null && File.Exists(mmprojFile) && Gguf.Read(mmprojFile) is { HasAudio: true };

    /// <summary>mmproj nur für Ton, ohne Bilder (z. B. Voxtral).</summary>
    public static bool AudioOnly(string? mmprojFile) =>
        mmprojFile != null && File.Exists(mmprojFile) && Gguf.Read(mmprojFile) is { HasImage: false, HasAudio: true };

    /// <summary>Für Windows/Desktop auf der Grafikkarte freigehalten.</summary>
    public const long Reserve = 800L << 20;

    /// <summary>Grafikspeicher, den ein Modell nutzen darf (gesamt minus Reserve); 0 = keine NVIDIA-Grafikkarte.</summary>
    public static long Budget(GpuInfo? gpu) => gpu is { VramTotalMb: > 0 } g ? ((long)g.VramTotalMb << 20) - Reserve : 0;

    /// <summary>Arbeitsspeicher, den ein Modell nutzen darf: gesamt minus 4 GB für Windows und Programme.</summary>
    public static long RamBudget(double totalGb) => Math.Max(0, (long)(totalGb * 1073741824) - (4L << 30));

    /// <summary>
    /// Eignung je Betriebsart bei gleichem Kontext und KV-Cache: nur VRAM, RAM + VRAM (ideale Aufteilung: bei MoE möglichst
    /// wenige Experten im RAM, sonst möglichst viele Schichten auf der GPU) und nur CPU. Ideal = Einstellungen für die Betriebsart.
    /// </summary>
    public static ModeCheck[] Check(LlamaSettings e, GgufInfo g, long mm, long budget, long ramBudget)
    {
        bool fa = e.FlashAttn != "off";
        Estimate Est(int ngl, int moe, bool cpu) => VramEstimate.Calculate(g, e.Context, ngl, moe, e.CacheK, e.CacheV, fa, mm, cpu);

        // nur VRAM
        LlamaSettings v = e.Copy();
        v.Placement = Placement.Gpu;
        v.CpuMoe = 0;
        Estimate ve = Est(999, 0, false);
        ModeCheck vram = budget <= 0 ? new(Fitness.Unknown, Lang.T("models.noGraphicsCard"), v, ve)
            : ve.Gpu <= budget * 0.92 ? new(Fitness.Good, Lang.T("fit.good"), v, ve)
            : ve.Gpu <= budget + Reserve ? new(Fitness.Tight, Lang.T("fit.tight"), v, ve)
            : new(Fitness.Bad, Lang.T("models.tooLarge"), v, ve);

        // RAM + VRAM
        LlamaSettings h = e.Copy();
        ModeCheck hybrid;
        if (budget <= 0) hybrid = new(Fitness.Unknown, Lang.T("models.noGraphicsCard"), h, Est(0, 0, true));
        else if (vram.Fit == Fitness.Good)
        {
            // passt ganz in den Grafikspeicher: RAM + VRAM nur als Wahl, z. B. für mehr Kontext; Vorschlag = halbe Experten bzw. Schichten
            h.Placement = g.IsMoe ? Placement.Gpu : Placement.Mixed;
            h.CpuMoe = g.IsMoe ? Math.Max(1, g.Layers / 2) : 0;
            h.GpuLayers = g.IsMoe ? g.Layers : Math.Max(1, g.Layers / 2);
            hybrid = new(Fitness.NotNeeded, Lang.T("models.notNeeded"), h, Est(g.IsMoe ? 999 : h.GpuLayers, h.CpuMoe, false));
        }
        else
        {
            Estimate? found = null;
            if (g.IsMoe)
                for (int moe = 1; moe <= g.Layers && found == null; moe++)
                    if (Est(999, moe, false) is { } x && x.Gpu <= budget) { found = x; h.Placement = Placement.Gpu; h.CpuMoe = moe; }
            for (int ngl = g.Layers - 1; ngl >= 1 && found == null; ngl--)
                if (Est(ngl, 0, false) is { } x && x.Gpu <= budget) { found = x; h.Placement = Placement.Mixed; h.GpuLayers = ngl; h.CpuMoe = 0; }
            if (found == null) hybrid = new(Fitness.Bad, Lang.T("models.doesNotFit"), h, Est(1, 0, false));
            else if (found.Ram > ramBudget) hybrid = new(Fitness.Bad, Lang.T("models.tooLittleRam"), h, found);
            else if (h.Placement == Placement.Gpu) hybrid = new(Fitness.Good, Lang.T("models.suitableMoe0Layers", h.CpuMoe), h, found);
            else hybrid = new(Fitness.Tight, Lang.T("models.slow01Layers", h.GpuLayers, g.Layers), h, found);
        }

        // nur CPU
        LlamaSettings c = e.Copy();
        c.Placement = Placement.Cpu;
        Estimate ce = Est(0, 0, true);
        ModeCheck cpu = ce.Ram <= ramBudget * 0.9 ? new(Fitness.Tight, Lang.T("fit.goodSlow"), c, ce)
            : ce.Ram <= ramBudget ? new(Fitness.Tight, Lang.T("fit.tightSlow"), c, ce)
            : new(Fitness.Bad, Lang.T("models.tooLittleRam"), c, ce);
        return new[] { vram, hybrid, cpu };
    }

    /// <summary>GPU, sonst MoE-Experten in den RAM, sonst Schichten aufteilen, sonst CPU – bei gleichem Kontext.</summary>
    public static void Fit(LlamaSettings e, GgufInfo g, long mm, long budget)
    {
        if (budget <= 0) return;
        bool fa = e.FlashAttn != "off";
        long Gpu(int ngl, int moe) => VramEstimate.Calculate(g, e.Context, ngl, moe, e.CacheK, e.CacheV, fa, mm, false).Gpu;
        if (Gpu(999, 0) <= budget) { e.Placement = Placement.Gpu; e.CpuMoe = 0; return; }
        if (g.IsMoe)
            for (int moe = 1; moe <= g.Layers; moe++)
                if (Gpu(999, moe) <= budget) { e.Placement = Placement.Gpu; e.CpuMoe = moe; return; }
        for (int ngl = g.Layers; ngl >= 1; ngl--)
            if (Gpu(ngl, 0) <= budget) { e.Placement = Placement.Mixed; e.GpuLayers = ngl; e.CpuMoe = 0; return; }
        e.Placement = Placement.Cpu;
        e.CpuMoe = 0;
    }

    /// <summary>mmproj-Dateien im Modellordner (für die Auswahl „Bildverständnis“), relativ.</summary>
    public static List<string> MmprojFiles() =>
        AllFiles().Where(f => Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Alle Teile einer Datei („-00001-of-00003“ → alle Teile im selben Ordner), als volle Pfade, nur vorhandene.</summary>
    public static IEnumerable<string> FileParts(string rel)
    {
        string full = Full(rel);
        Match part = Regex.Match(Path.GetFileName(full), @"^(.*)-\d{5}-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase);
        string dir = Path.GetDirectoryName(full)!;
        IEnumerable<string> hits = part.Success
            ? Directory.Exists(dir) ? Directory.GetFiles(dir, $"{part.Groups[1].Value}-*-of-{part.Groups[2].Value}.gguf") : Array.Empty<string>()
            : new[] { full };
        return hits.Where(File.Exists);
    }
}

/// <summary>Eignung einer Betriebsart: Unknown = keine Grafikkarte, NotNeeded = geht, aber nicht nötig.</summary>
internal enum Fitness { Good, Tight, Bad, NotNeeded, Unknown }

/// <summary>Ergebnis je Betriebsart: Bewertung, kurzer Text, Einstellungen dafür und deren Speicherbedarf.</summary>
internal sealed record ModeCheck(Fitness Fit, string Text, LlamaSettings Ideal, Estimate Use);
