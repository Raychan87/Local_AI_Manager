using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Ein Modell aus dem Katalog von Basalt (docs/models/models.json): Familie mit Hugging-Face-Repo der Packs.</summary>
internal sealed record BasaltFamily(string Id, string Name, string Type, int MaxContext, IReadOnlyList<string> Input,
                                    bool ExpertsInRam, string? Pack, string? Guide)
{
    /// <summary>Repo der Packs („jesdga/Qwen4-35B-A3B-Basalt“) aus der Pack-Adresse; null = keins (z. B. selbst umwandeln).</summary>
    public string? Repo => Pack != null && Regex.Match(Pack, @"huggingface\.co/([^/]+/[^/?#]+)") is { Success: true } m ? m.Groups[1].Value : null;
    public bool Vision => Input.Contains("image", StringComparer.OrdinalIgnoreCase);
    /// <summary>Liest Video (laut Katalog); braucht bei Basalt „Bild: ja“ und FFmpeg.</summary>
    public bool Video => Input.Contains("video", StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Ein Pack in einem Repo auf Hugging Face (Quantisierung, z. B. NVFP4 oder STQ). Große Packs bestehen aus mehreren Teilen
/// (NAME-01.basalt, NAME-02.basalt …): geladen werden alle, gestartet wird Teil 1. Family = null: nicht im Katalog von Basalt.
/// </summary>
internal sealed record BasaltPack(BasaltFamily? Family, string Repo, IReadOnlyList<string> Parts, long Size)
{
    /// <summary>Namen der Abschnitte aus dem Dateikopf; null = nicht gelesen.</summary>
    public IReadOnlyCollection<string>? Sections { get; init; }
    /// <summary>
    /// Versteht Bilder? Meist steht der Bild-Encoder im Abschnitt „vision/mmproj“. Bei Familien, die ihn bei den Textgewichten
    /// ablegen, und ohne Dateikopf gilt der Katalog; null = unbekannt.
    /// </summary>
    public bool? Image => Sections?.Contains("vision/mmproj") == true ? true
        : Family == null || Sections == null || Basalt.ImageInText(Family) ? Family?.Vision : false;
    public bool ExpertsInRam => Family?.ExpertsInRam ?? Sections?.Contains("experts") == true;
    /// <summary>Name für den Eintrag: Familie bei Packs aus dem Katalog, sonst der Dateiname (sagt, welche Fassung es ist).</summary>
    public string EntryName => Family != null && Basalt.InCatalog(Repo) ? Family.Name
        : Regex.Replace(System.IO.Path.GetFileNameWithoutExtension(FileName), Parts.Count > 1 ? "-01$" : "$^", "");
    public string Path => Parts[0];
    public string FileName => System.IO.Path.GetFileName(Path);
    /// <summary>Anzeige: mehrteilig als „NAME-01…02.basalt“.</summary>
    public string Label => Parts.Count > 1
        ? Regex.Replace(FileName, @"-01\.basalt$", $"-01…{Parts.Count:00}.basalt", RegexOptions.IgnoreCase) : FileName;
    /// <summary>
    /// Ablage unter Data\Models\basalt (Teil 1): „&lt;Repo-Name&gt;/&lt;Datei&gt;“ für die Packs von Basalt selbst, sonst
    /// „&lt;Anbieter&gt;/&lt;Repo-Name&gt;/&lt;Datei&gt;“ – verschiedene Anbieter nutzen gleiche Repo-Namen.
    /// </summary>
    public string Target => TargetOf(Path);
    public string TargetOf(string part) => (Basalt.IsOwn(Repo) ? Repo.Split('/')[^1] : Repo) + "/" + System.IO.Path.GetFileName(part);
    /// <summary>Alle Teile liegen im Modellordner.</summary>
    public bool Present => Parts.All(p => File.Exists(Basalt.Full(TargetOf(p))));
}

/// <summary>
/// Angaben aus einer .basalt-Datei: Architektur und Chat-Protokoll (bestimmen Basalts „Dialekt“), Chat-Vorlage (falls im Pack)
/// und die Herstellerwerte (general.sampling.*, schon in API-Namen wie bei GGUF).
/// </summary>
internal sealed record BasaltPackInfo(string? Arch, string? Protocol, string? Template, Dictionary<string, string> Sampling)
{
    /// <summary>Enthält einen Bild-Encoder (ohne ihn startet Basalt mit --vision nicht); null = Datei nicht lesbar.</summary>
    public bool? Vision { get; init; }
    /// <summary>MoE-Modell (Abschnitt „experts“).</summary>
    public bool Experts { get; init; }
    public static readonly BasaltPackInfo Empty = new(null, null, null, new());
}

/// <summary>
/// Basalt: Inferenz-Server nur für NVIDIA Blackwell (Compute Capability 12.x), github.com/jesdga95/basalt. Liegt in
/// Tools\basalt (bin\basalt.exe, Python-Umgebung .venv per „uv sync“, cuBLAS 13 neben dem Programm). Modelle sind eigene
/// .basalt-Packs von Hugging Face in Data\Models\basalt; je Modell startet llama-swap ein eigenes
/// „basalt serve --model … --port ${PORT}“ (wie FastFlowLM und Strata).
/// </summary>
internal static class Basalt
{
    // Markierung bleibt wörtlich (der Manager findet daran seinen Abschnitt in vorhandenen config.yaml)
    public const string Marker = "  # --- vom Local AI Manager hinzugefügt (Basalt-Modelle) – darf angepasst werden ---";
    public const string Repo = "jesdga95/basalt";
    /// <summary>Konto von Basalt auf Hugging Face.</summary>
    private const string Owner = "jesdga";
    public const string Kind = "Basalt";

    /// <summary>Standard von Basalt für --max-context.</summary>
    public const int DefaultContext = 8192;

    /// <summary>Wählbare Kontextlängen in k (1024 Token).</summary>
    public static readonly int[] ContextSteps = { 16, 32, 48, 64, 96, 128, 192, 256, 384, 512, 1024 };

    // ------------------------------------------------------------------ Pfade

    public static string Folder => Path.Combine(Paths.Root, "Tools", "basalt");
    public static string Bin => Path.Combine(Folder, "bin");
    public static string Exe => Path.Combine(Bin, Platform.Exe("basalt"));
    public static string VenvPython => OperatingSystem.IsWindows()
        ? Path.Combine(Folder, ".venv", "Scripts", "python.exe")
        : Path.Combine(Folder, ".venv", "bin", "python");
    public static string ModelFolder => Path.Combine(Paths.Root, "Data", "Models", "basalt");

    /// <summary>Programm samt Python-Umgebung vorhanden.</summary>
    public static bool Present() => File.Exists(Exe) && File.Exists(VenvPython);

    /// <summary>Dateien von cuBLAS 13, die Basalt zur Laufzeit lädt (Windows: DLLs neben basalt.exe).</summary>
    public static readonly string[] CublasWindows = { "cublas64_13.dll", "cublasLt64_13.dll" };

    /// <summary>Linux: cuBLAS-Bibliotheken (libcublas.so.13, libcublasLt.so.13 …) – Muster für das Kopieren.</summary>
    public static bool IsCublasFile(string name) => OperatingSystem.IsWindows()
        ? CublasWindows.Contains(name, StringComparer.OrdinalIgnoreCase)
        : Regex.IsMatch(name, @"^libcublas(Lt)?\.so(\.\d+)*$");

    public static bool CublasPresent() => OperatingSystem.IsWindows()
        ? CublasWindows.All(f => File.Exists(Path.Combine(Bin, f)))
        : Directory.Exists(Bin) && Directory.GetFiles(Bin).Any(f => Path.GetFileName(f).StartsWith("libcublasLt.so.13", StringComparison.Ordinal));

    // ------------------------------------------------------------------ FFmpeg (Video)

    /// <summary>
    /// Bibliotheken eines „shared“-Builds von FFmpeg (Windows: avformat-62.dll …, Linux: libavformat.so.62 …). Basalt lädt sie
    /// für Video zur Laufzeit (docs/platforms.md: FFmpeg 6 bis 9, neben basalt, im PATH bzw. vom System-Lader).
    /// </summary>
    public static bool IsFfmpegFile(string name) => OperatingSystem.IsWindows()
        ? Regex.IsMatch(name, @"^(avcodec|avdevice|avfilter|avformat|avutil|postproc|swresample|swscale)-\d+\.dll$", RegexOptions.IgnoreCase)
        : Regex.IsMatch(name, @"^lib(avcodec|avdevice|avfilter|avformat|avutil|postproc|swresample|swscale)\.so\.\d+$");

    /// <summary>
    /// Ordner, in dem Basalt FFmpeg findet (avformat von FFmpeg 6–9 = Version 60–63): neben basalt, sonst Windows im PATH,
    /// Linux in den Systembibliotheken. null = nicht gefunden – Video ist dann bei Basalt aus.
    /// </summary>
    public static string? FfmpegFolder()
    {
        static bool Has(string dir) => Enumerable.Range(60, 4).Any(v => File.Exists(Path.Combine(dir,
            OperatingSystem.IsWindows() ? $"avformat-{v}.dll" : $"libavformat.so.{v}")));
        try
        {
            if (Has(Bin)) return Bin;
            IEnumerable<string> dirs = OperatingSystem.IsWindows()
                ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : new[] { "/usr/lib/x86_64-linux-gnu", "/usr/lib64", "/usr/lib", "/usr/local/lib" };
            return dirs.FirstOrDefault(d => Path.IsPathRooted(d) && Has(d));
        }
        catch { return null; }
    }

    /// <summary>Befehl in config.yaml: relativ zum Local_AI-Ordner (dort startet llama-swap), mit /.</summary>
    private static string CommandName => "Tools/basalt/bin/" + Platform.Exe("basalt");

    // ------------------------------------------------------------------ Version, Prüfung

    /// <summary>Version aus „basalt --version“, z. B. „v0.8.0“; null = nicht ermittelbar.</summary>
    public static async Task<string?> VersionAsync(string? exe = null)
    {
        exe ??= Exe;
        if (!File.Exists(exe)) return null;
        (_, string text) = await RunAsync(exe, "--version", 20000);
        Match m = Regex.Match(text, @"v?(\d+\.\d+\.\d+)");
        return m.Success ? "v" + m.Groups[1].Value : null;
    }

    /// <summary>„basalt doctor“: Treiber, GPU, cuBLAS, Python-Pakete. Code 0 = keine Probleme. Ausgabe auch in Data/Logs/basalt-doctor.log.</summary>
    public static async Task<(int Code, string Text)> DoctorAsync()
    {
        if (!File.Exists(Exe)) return (-1, Lang.T("basalt.notInstalled"));
        (int code, string text) = await RunAsync(Exe, "doctor", 60000);
        try { await File.WriteAllTextAsync(Paths.Log("basalt-doctor.log"), text, new UTF8Encoding(false)); } catch { }
        return (code, text.Trim());
    }

    /// <summary>Fehlerzeilen aus der Ausgabe von „basalt doctor“ („error: …“), kurz für Meldungen.</summary>
    public static string DoctorErrors(string text) =>
        string.Join("\n", text.Split('\n').Select(z => z.Trim()).Where(z => z.Contains("error:", StringComparison.OrdinalIgnoreCase))
                              .Select(z => Regex.Replace(z, @"^basalt doctor:\s*", "")).Take(4));

    // ------------------------------------------------------------------ Katalog

    /// <summary>Zuletzt gelesener Katalog (null = noch nicht gelesen).</summary>
    public static List<BasaltFamily>? Catalog { get; private set; }

    /// <summary>
    /// Katalog docs/models/models.json aus dem Zweig main auf GitHub (neue Modelle kommen dort vor dem nächsten Release
    /// hinzu); ohne Internet die Datei aus Tools\basalt (kommt mit dem Release).
    /// </summary>
    public static async Task<List<BasaltFamily>> ReadCatalogAsync(CancellationToken ct = default)
    {
        string file = Path.Combine(Folder, "docs", "models", "models.json");
        string json;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            json = await LlamaModels.Http.GetStringAsync($"https://raw.githubusercontent.com/{Repo}/main/docs/models/models.json", cts.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested && File.Exists(file)) { json = await File.ReadAllTextAsync(file, ct); }
        var list = new List<BasaltFamily>();
        using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (Json.Field(doc.RootElement, "models") is JsonElement arr && arr.ValueKind == JsonValueKind.Array)
            foreach (JsonElement e in arr.EnumerateArray())
            {
                if (Json.Text(e, "id") is not string id) continue;
                list.Add(new BasaltFamily(id, Json.Text(e, "name") ?? id, Json.Text(e, "type") ?? "", (int)(Json.Number(e, "maxContext") ?? 0),
                                          Json.Items(e, "input").ToList(),
                                          e.TryGetProperty("expertsInRam", out JsonElement r) && r.ValueKind == JsonValueKind.True,
                                          Json.Text(e, "pack"), Json.Text(e, "guide")));
            }
        Catalog = list;
        return list;
    }

    /// <summary>Katalog lesen, falls noch nicht geschehen. Ohne ihn geht es weiter, nur Familie und Kontextlänge fehlen dann.</summary>
    public static async Task EnsureCatalogAsync(CancellationToken ct)
    {
        if (Catalog != null) return;
        try { await ReadCatalogAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { ManagerLog.Write("Basalt-Katalog nicht lesbar: " + ex.Message); }
    }

    /// <summary>
    /// Familie zu einer Datei: ID der Familie im Dateinamen („Qwen4-35B-A3B-NVFP4.basalt“), sonst Ordner = Repo laut Katalog,
    /// sonst ID im Ordnernamen („Swift-Qwen4-35B-A3B-Basalt“ von anderen Anbietern).
    /// </summary>
    public static BasaltFamily? FamilyOf(string? file)
    {
        if (file == null) return null;
        string folder = Path.GetFileName(Path.GetDirectoryName(Paths.Native(file)) ?? "");
        return FamilyIn(Path.GetFileName(file)) ?? FamilyOfRepo(folder);
    }

    /// <summary>Familie zu einem Repo („Anbieter/Name“ oder nur der Name); null = nicht im Katalog.</summary>
    public static BasaltFamily? FamilyOfRepo(string repo)
    {
        string name = repo.Split('/')[^1];
        return Catalog?.FirstOrDefault(f => f.Repo != null && string.Equals(f.Repo.Split('/')[^1], name, StringComparison.OrdinalIgnoreCase))
            ?? FamilyIn(name);
    }

    /// <summary>Familie, deren ID im Namen vorkommt (die längste).</summary>
    private static BasaltFamily? FamilyIn(string name) =>
        Catalog?.Where(f => name.Contains(f.Id, StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f.Id.Length).FirstOrDefault();

    /// <summary>Steht das Repo im Katalog von Basalt?</summary>
    public static bool InCatalog(string repo) => Catalog?.Any(f => string.Equals(f.Repo, repo, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Repo von Basalt selbst oder aus dem Katalog (liegt ohne Anbieter-Ordner).</summary>
    public static bool IsOwn(string repo) => repo.StartsWith(Owner + "/", StringComparison.OrdinalIgnoreCase) || InCatalog(repo);

    /// <summary>Repo einer Datei: aus dem Anbieter-Ordner, sonst laut Katalog bzw. von Basalt selbst; null = unbekannt.</summary>
    public static string? RepoOf(string? file)
    {
        string[] p = file?.Split('/') ?? Array.Empty<string>();
        if (p.Length == 3) return p[0] + "/" + p[1];
        if (p.Length != 2) return FamilyOf(file)?.Repo;
        return Catalog?.Select(f => f.Repo).FirstOrDefault(r => r != null && r.EndsWith("/" + p[0], StringComparison.OrdinalIgnoreCase))
            ?? (p[0].EndsWith("-Basalt", StringComparison.OrdinalIgnoreCase) ? Owner + "/" + p[0] : FamilyOf(file)?.Repo);
    }

    /// <summary>Familien, deren Bild-Encoder bei den Textgewichten liegt (Basalt: vision_layers_key in serve/models/*.py).</summary>
    public static bool ImageInText(BasaltFamily f) =>
        f.Id.StartsWith("Mistral-5", StringComparison.OrdinalIgnoreCase) || f.Id.StartsWith("Muse-Glimmer", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Packs eines Repos, nach Größe. Dazu wird von jedem nur der Dateikopf (64 KiB) gelesen: er nennt die Abschnitte, also ob
    /// ein Bild-Encoder und Experten dabei sind.
    /// </summary>
    public static async Task<List<BasaltPack>> PacksAsync(string repo, CancellationToken ct)
    {
        await EnsureCatalogAsync(ct);
        List<BasaltPack> packs = Group(repo, await RepoFilesAsync(repo, ct));
        using var limit = new SemaphoreSlim(8);
        BasaltPack[] read = await Task.WhenAll(packs.Select(async p =>
        {
            await limit.WaitAsync(ct);
            try { return p with { Sections = (await RemoteSectionsAsync(repo, p.Path, ct))?.Keys }; }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                ManagerLog.Write($"Basalt-Dateikopf nicht gelesen ({repo}/{p.Path}): {ex.Message}");
                return p;
            }
            finally { limit.Release(); }
        }));
        return read.OrderBy(p => p.Size).ToList();
    }

    /// <summary>Abschnitte einer .basalt-Datei auf Hugging Face, ohne sie zu laden.</summary>
    private static async Task<Dictionary<string, (long Offset, long Size, int Part)>?> RemoteSectionsAsync(string repo, string path, CancellationToken ct) =>
        ParseSections(await RemoteBytesAsync(repo, path, 0, HeadBytes, ct));

    /// <summary>Stück einer Datei auf Hugging Face (genau count Bytes, sonst Fehler).</summary>
    internal static async Task<byte[]> RemoteBytesAsync(string repo, string path, long offset, int count, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(count > HeadBytes ? 120 : 20));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://huggingface.co/{repo}/resolve/main/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}");
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, offset + count - 1);
        using HttpResponseMessage r = await LlamaModels.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        r.EnsureSuccessStatusCode();
        // 200 statt 206: der Server schickt die ganze Datei von vorn, das Stück wäre falsch
        if (offset > 0 && r.StatusCode != System.Net.HttpStatusCode.PartialContent) throw new IOException("Range nicht unterstützt");
        await using Stream s = await r.Content.ReadAsStreamAsync(cts.Token);
        var bytes = new byte[count];
        await s.ReadExactlyAsync(bytes, cts.Token);
        return bytes;
    }

    /// <summary>.basalt-Dateien eines Repos mit Größe.</summary>
    private static async Task<List<(string Path, long Size)>> RepoFilesAsync(string repo, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using HttpResponseMessage r = await LlamaModels.Http.GetAsync($"https://huggingface.co/api/models/{repo}/tree/main?recursive=true", cts.Token);
        if ((int)r.StatusCode is 401 or 403) throw HuggingFace.AccessDenied(r, repo);
        if ((int)r.StatusCode == 404) throw new Exception(Lang.T("models.repo0NotFound", repo));
        r.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        var files = new List<(string Path, long Size)>();
        foreach (JsonElement e in doc.RootElement.EnumerateArray())
        {
            string? path = Json.Text(e, "path");
            if (Json.Text(e, "type") != "file" || path == null || !path.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase)) continue;
            double size = (Json.Field(e, "lfs") is JsonElement lfs ? Json.Number(lfs, "size") : null) ?? Json.Number(e, "size") ?? 0;
            files.Add((path, (long)size));
        }
        return files;
    }

    /// <summary>Teile NAME-01.basalt, NAME-02.basalt … zu einem Pack zusammenfassen; übrige Dateien je ein Pack.</summary>
    private static List<BasaltPack> Group(string repo, List<(string Path, long Size)> files)
    {
        BasaltFamily? FamilyFor(string path) => FamilyOf(repo + "/" + Path.GetFileName(path));
        var packs = new List<BasaltPack>();
        var grouped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string Path, long Size) first in files.Where(x => x.Path.EndsWith("-01.basalt", StringComparison.OrdinalIgnoreCase)))
        {
            string stem = first.Path[..^"01.basalt".Length];
            var parts = new List<(string Path, long Size)> { first };
            for (int i = 2; files.FirstOrDefault(x => string.Equals(x.Path, $"{stem}{i:00}.basalt", StringComparison.OrdinalIgnoreCase))
                             is { Path: not null } next; i++)
                parts.Add(next);
            if (parts.Count < 2) continue;
            grouped.UnionWith(parts.Select(p => p.Path));
            packs.Add(new BasaltPack(FamilyFor(first.Path), repo, parts.Select(p => p.Path).ToList(), parts.Sum(p => p.Size)));
        }
        packs.AddRange(files.Where(x => !grouped.Contains(x.Path)).Select(x => new BasaltPack(FamilyFor(x.Path), repo, new[] { x.Path }, x.Size)));
        return packs;
    }

    /// <summary>Pack (alle Teile) nach Data\Models\basalt\&lt;Repo&gt;\ laden (erst als .part, gleiche Größe wird übersprungen).</summary>
    public static Task LoadAsync(BasaltPack p, IProgress<(string Text, double Share)> progress, CancellationToken ct) =>
        LlamaModels.LoadAsync(p.Repo, p.Parts, part => Paths.Native(p.TargetOf(part)), progress, ct, folder: ModelFolder);

    /// <summary>Passt das Pack in diesen PC? Basalt legt Experten von MoE-Modellen selbst in den RAM; Werte sind Schätzungen aus der Dateigröße.</summary>
    public static (Fitness Fit, string Short, string Text) Fit(long size, bool expertsInRam, GpuInfo? gpu)
    {
        long vram = gpu is { VramTotalMb: > 0 } g ? (long)g.VramTotalMb << 20 : 0;
        (_, double ramGb) = SystemInfo.Ram();
        long ram = Math.Max(0, (long)((ramGb - 8) * 1073741824));
        string gb(long b) => (b / 1073741824.0).ToString("0.0", CultureInfo.CurrentCulture) + " GB";
        if (vram <= 0) return (Fitness.Unknown, "", Lang.T("basalt.fitUnknown"));
        if (!expertsInRam)
        {
            // Neben der Datei braucht Basalt Platz für Puffer, Reserve und Kontext, dazu kommt der Desktop. Grenzen aus Basalts
            // Speicherplan (--gpu-plan) für Muse Glimmer 1.5 auf 16 GB: 5,0 GB Rest = 128k Kontext, 3,5 GB = 49k, 2,1 GB = startet nicht.
            double rest = (vram - size) / 1073741824.0;
            if (rest >= 4.5) return (Fitness.Good, "✓ " + Lang.T("fit.good"), Lang.T("basalt.fitVram", gb(size), gb(vram)));
            if (rest >= 2.8) return (Fitness.Tight, Lang.T("basalt.fitTightShort"), Lang.T("basalt.fitTight", gb(size), gb(vram)));
            return (Fitness.Bad, Lang.T("models.tooLarge2"), Lang.T("basalt.fitTooLargeDense", gb(size), gb(vram)));
        }
        if (size <= vram * 0.85) return (Fitness.Good, "✓ " + Lang.T("fit.good"), Lang.T("basalt.fitVram", gb(size), gb(vram)));
        if (size <= vram * 0.85 + ram) return (Fitness.Tight, Lang.T("basalt.fitRamShort"), Lang.T("basalt.fitRam", gb(size), gb(vram), gb(ram)));
        return (Fitness.Bad, Lang.T("models.tooLarge2"), Lang.T("basalt.fitTooLarge", gb(size), gb(vram), gb(ram)));
    }

    // ------------------------------------------------------------------ Dateien

    /// <summary>Pfad relativ zum Modellordner (mit /) zu einer Datei darin.</summary>
    public static string Rel(string fullPath) => Path.GetRelativePath(ModelFolder, fullPath).Replace('\\', '/');
    public static string Full(string rel) => Path.Combine(ModelFolder, Paths.Native(rel));

    /// <summary>
    /// .basalt-Dateien im Modellordner (auch in Unterordnern), relativ und mit /. Teile 2, 3 … eines mehrteiligen Packs
    /// fehlen (sie gehören zu Teil 1, siehe <see cref="PartsOf"/>).
    /// </summary>
    public static List<string> AllFiles() =>
        Directory.Exists(ModelFolder)
            ? Directory.GetFiles(ModelFolder, "*.basalt", SearchOption.AllDirectories).Where(f => !IsFollowPart(f))
                       .Select(Rel).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
            : new();

    /// <summary>NAME-02.basalt (oder höher) neben einem NAME-01.basalt.</summary>
    private static bool IsFollowPart(string full) =>
        Regex.Match(full, @"^(.*)-(\d{2})\.basalt$", RegexOptions.IgnoreCase) is { Success: true } m
        && int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) >= 2 && File.Exists(m.Groups[1].Value + "-01.basalt");

    /// <summary>Volle Pfade aller vorhandenen Teile eines Packs (Teil 1 und folgende NAME-02.basalt …); sonst nur die Datei.</summary>
    public static List<string> PartsOf(string rel)
    {
        string full = Full(rel);
        var parts = new List<string> { full };
        if (!full.EndsWith("-01.basalt", StringComparison.OrdinalIgnoreCase)) return parts;
        string stem = full[..^"01.basalt".Length];
        for (int i = 2; File.Exists($"{stem}{i:00}.basalt"); i++) parts.Add($"{stem}{i:00}.basalt");
        return parts;
    }

    /// <summary>Größe aller Teile in Byte (fehlende zählen 0).</summary>
    public static long SizeOf(string rel) => PartsOf(rel).Sum(p => File.Exists(p) ? new FileInfo(p).Length : 0);

    /// <summary>Pack samt aller Teile löschen.</summary>
    public static void DeleteFiles(string rel)
    {
        foreach (string p in PartsOf(rel)) File.Delete(p);
    }

    /// <summary>„… serve --model Data/Models/basalt/a/b.basalt“; Gruppe 1 = Pfad.</summary>
    private const string ModelPattern = @"--model\s+""?([^""\s]+\.basalt)";
    private const string ServePattern = @"\bbasalt(?:\.exe)?""?\s+serve\b";
    private const string Prefix = "Data/Models/basalt/";

    public static bool IsBlock(string block) => Regex.IsMatch(block, ServePattern);

    /// <summary>Datei eines Eintrags relativ zum Modellordner; null = keine.</summary>
    public static string? FileOf(string block)
    {
        if (Regex.Match(block, ModelPattern) is not { Success: true } m) return null;
        string p = m.Groups[1].Value.Replace('\\', '/');
        if (p.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return p[Prefix.Length..];
        string full = Path.IsPathRooted(Paths.Native(p)) ? Paths.Native(p) : Path.GetFullPath(Path.Combine(Paths.Root, Paths.Native(p)));
        return Rel(full);
    }

    /// <summary>Dateien, die config.yaml schon nutzt.</summary>
    public static HashSet<string> Used()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (ConfigFile.Model m in ConfigFile.Models().Where(m => m.Kind == Kind))
                if (ConfigFile.Block(m.Id) is List<string> b && FileOf(string.Join("\n", b)) is string f) used.Add(f);
        }
        catch { }
        return used;
    }

    public static List<string> Unused()
    {
        HashSet<string> used = Used();
        return AllFiles().Where(f => !used.Contains(f)).ToList();
    }

    // ------------------------------------------------------------------ config.yaml

    /// <summary>
    /// Eintrag für ein Modell. --alias = ID (Basalt antwortet nur auf den Alias oder den Dateinamen), useModelName schickt sie
    /// auch für Aliase des Eintrags; --health-loading 503: llama-swap wartet, bis das Modell geladen ist.
    /// </summary>
    public static List<string> NewBlock(string id, string file, string name, int ttl, bool vision, int? context)
    {
        var b = new List<string>
        {
            $"  {id}:   # Basalt-Modell {Path.GetFileName(file)}, übernommen am {DateTime.Now:dd.MM.yyyy}",
            "    name: " + LlamaSettings.YamlText(ModelBlock.WithPrefix(Kind, name)),
            $"    cmd: {CommandName} serve --model {Prefix}{file} --alias {id} --port ${{PORT}} --health-loading 503",
            "    proxy: http://127.0.0.1:${PORT}",
            "    checkEndpoint: /health",
            $"    useModelName: {LlamaSettings.YamlText(id)}",
        };
        // Linux: cuBLAS liegt neben basalt (wie beim Installieren kopiert)
        if (!OperatingSystem.IsWindows()) b.AddRange(new[] { "    env:", $"      - \"LD_LIBRARY_PATH={Bin}\"" });
        ModelBlock.SetCommon(b, ModelBlock.WithPrefix(Kind, name), ttl, vision, VideoFlag(file, vision));
        SetContext(b, context);
        SetVision(b, vision);
        return b;
    }

    private static int CmdLine(List<string> b) => b.FindIndex(z => Regex.IsMatch(z, @"^    cmd:"));

    /// <summary>Kontextlänge aus „--max-context N“; null = Standard von Basalt (8192).</summary>
    public static int? ReadContext(IReadOnlyList<string> block) =>
        Regex.Match(string.Join("\n", block), @"(?m)^    cmd:.*?--max-context[ =](\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;

    public static void SetContext(List<string> b, int? tokens)
    {
        int c = CmdLine(b);
        if (c < 0) return;
        string line = Regex.Replace(b[c], @"\s+--max-context[ =]\d+", "");
        if (tokens is int k) line = line.TrimEnd() + $" --max-context {k}";
        b[c] = line;
    }

    /// <summary>Bilder: „--vision dynamic“ (Encoder leiht sich Speicher nur beim Lesen eines Bildes); ohne = aus.</summary>
    public static void SetVision(List<string> b, bool vision)
    {
        int c = CmdLine(b);
        if (c < 0) return;
        string line = Regex.Replace(b[c], @"\s+--vision(?:[ =](?!-)\S+)?", "");
        if (vision) line = line.TrimEnd() + " --vision dynamic";
        b[c] = line;
    }

    /// <summary>
    /// metadata.video für den Chat (schickt dann Videos): Familie liest Video laut Katalog, Bildverständnis an (--vision dynamic)
    /// und FFmpeg gefunden – ohne FFmpeg lehnt Basalt Videos ab.
    /// </summary>
    public static bool VideoFlag(string? file, bool vision) => vision && FamilyOf(file)?.Video == true && FfmpegFolder() != null;

    /// <summary>
    /// metadata.video aller Basalt-Einträge an den Stand anpassen (z. B. nach dem Laden von FFmpeg). Gibt die Zahl der geänderten
    /// Einträge zurück; nur bei > 0 muss llama-swap neu starten.
    /// </summary>
    public static int SyncVideo()
    {
        if (Catalog == null || !File.Exists(Paths.SwapConfig)) return 0;
        var changed = new List<(string Id, List<string> Lines, string? Group)>();
        foreach (ConfigFile.Model m in ConfigFile.Models().Where(m => m.Kind == Kind))
        {
            if (ConfigFile.Block(m.Id) is not List<string> b || FileOf(string.Join("\n", b)) is not string file) continue;
            bool vision = ModelBlock.ReadVision(b), want = VideoFlag(file, vision);
            if (ModelBlock.ReadVideo(b) == want) continue;
            ModelBlock.SetCommon(b, ModelBlock.ReadName(b), ModelBlock.ReadTtl(b), vision, want);
            changed.Add((m.Id, b, null));
        }
        if (changed.Count > 0) ConfigFile.ReplaceBlocks(changed);
        return changed.Count;
    }

    /// <summary>Datei als neues Modell eintragen (Gruppe gpu). Gibt die ID zurück.</summary>
    public static string AddEntry(string file, string name, int ttl, bool vision, int? context)
    {
        if (!File.Exists(Paths.SwapConfig)) throw new Exception(Lang.T("models.configYamlMissing"));
        HashSet<string> ids = ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig));
        string id = ConfigFile.FreeId(SuggestId(file), ids);
        ConfigFile.Insert(Marker, new[] { (id, NewBlock(id, file, name, ttl, vision, context)) }, "gpu");
        return id;
    }

    /// <summary>Vorschlag für die ID: Dateiname ohne .basalt, klein.</summary>
    public static string SuggestId(string file) =>
        "basalt-" + Regex.Replace(Path.GetFileNameWithoutExtension(file), @"[^A-Za-z0-9._-]+", "-").ToLowerInvariant();

    // ------------------------------------------------------------------ Inhalt einer .basalt-Datei

    // Kopf laut Basalt (tools/model_file.py): 64 KiB; 64 Byte Kopf (Magic „BASALTMF“, Version, Anzahl Abschnitte …),
    // dann je Abschnitt 128 Byte (Name 64, Offset 8, Größe 8, SHA-256 32, Teil 1, Rest 15)
    internal const int HeadBytes = 64 << 10;
    private const int HeadSize = 64, EntrySize = 128;

    private static readonly Dictionary<string, (DateTime Time, long Size, BasaltPackInfo Info)> packCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Angaben aus der Datei (Pfad relativ zum Modellordner): Abschnitt „meta“ (gguf_kv) und „tokenizer/chat_template.jinja“.
    /// Gemerkt je Datei, solange Größe und Zeitstempel gleich bleiben (meta ist über 10 MB groß). Unlesbar → Empty.
    /// </summary>
    public static BasaltPackInfo ReadPack(string? rel)
    {
        if (rel == null) return BasaltPackInfo.Empty;
        string full = Full(rel);
        try
        {
            var fi = new FileInfo(full);
            if (!fi.Exists) return BasaltPackInfo.Empty;
            lock (packCache)
                if (packCache.TryGetValue(full, out var c) && c.Time == fi.LastWriteTimeUtc && c.Size == fi.Length) return c.Info;
            BasaltPackInfo info = ReadPackFile(full);
            lock (packCache) packCache[full] = (fi.LastWriteTimeUtc, fi.Length, info);
            return info;
        }
        catch { return BasaltPackInfo.Empty; }
    }

    /// <summary>Abschnitte aus dem Dateikopf; null = keine .basalt-Datei.</summary>
    internal static Dictionary<string, (long Offset, long Size, int Part)>? ParseSections(byte[] head)
    {
        if (Encoding.ASCII.GetString(head, 0, 8) != "BASALTMF") return null;
        int n = (int)BitConverter.ToUInt32(head, 12);
        if (n <= 0 || HeadSize + n * EntrySize > HeadBytes) return null;
        var sections = new Dictionary<string, (long Offset, long Size, int Part)>();
        for (int i = 0; i < n; i++)
        {
            int at = HeadSize + i * EntrySize;
            string name = Encoding.UTF8.GetString(head, at, 64).TrimEnd('\0');
            sections[name] = ((long)BitConverter.ToUInt64(head, at + 64), (long)BitConverter.ToUInt64(head, at + 72), head[at + 112]);
        }
        return sections;
    }

    private static BasaltPackInfo ReadPackFile(string full)
    {
        var head = new byte[HeadBytes];
        using (FileStream f = File.OpenRead(full))
            if (f.ReadAtLeast(head, HeadBytes, false) < HeadBytes) return BasaltPackInfo.Empty;
        if (ParseSections(head) is not { } sections) return BasaltPackInfo.Empty;

        // Teil 2, 3 … liegen neben Teil 1: NAME-01.basalt → NAME-02.basalt
        byte[]? Read(string name, long max)
        {
            if (!sections.TryGetValue(name, out var s) || s.Size <= 0 || s.Size > max) return null;
            string file = s.Part == 0 ? full : Regex.Replace(full, @"-01\.basalt$", $"-{s.Part + 1:00}.basalt", RegexOptions.IgnoreCase);
            using FileStream f = File.OpenRead(file);
            f.Seek(s.Offset, SeekOrigin.Begin);
            var b = new byte[s.Size];
            return f.ReadAtLeast(b, b.Length, false) == b.Length ? b : null;
        }

        string? arch = null, protocol = null, template = null;
        bool? vision = sections.ContainsKey("vision/mmproj") ? true : null;
        var sampling = new Dictionary<string, string>();
        if (Read("meta", 256L << 20) is byte[] meta)
        {
            using JsonDocument doc = JsonDocument.Parse(meta);
            if (Json.Field(doc.RootElement, "gguf_kv") is JsonElement kv && kv.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty p in kv.EnumerateObject())
                {
                    if (p.Name == "general.architecture") arch = Json.Text(kv, p.Name);
                    else if (p.Name == "tokenizer.chat_protocol") protocol = Json.Text(kv, p.Name);
                    else if (p.Name == "tokenizer.chat_template") template = Json.Text(kv, p.Name);
                    else if (p.Name == "tokenizer.ggml.pre" && Json.Text(kv, p.Name) == "qwen4") protocol ??= "qwen4";   // wie Basalt: Qwen4-Tokenizer = Qwen4-Protokoll
                    else if (p.Name.StartsWith("general.sampling.", StringComparison.Ordinal) && SamplingDefaults.ApiName(p.Name[17..]) is string api)
                    {
                        object? v = p.Value.ValueKind switch
                        {
                            JsonValueKind.Number when p.Value.TryGetInt64(out long l) => l,
                            JsonValueKind.Number => p.Value.GetDouble(),
                            JsonValueKind.String => p.Value.GetString(),
                            _ => null,
                        };
                        if (SamplingDefaults.Text(v) is string text) sampling[api] = text;
                    }
                }
            // wie Basalt (serve/engine/modelfile.py): diese beiden legen den Bild-Encoder bei den Textgewichten ab
            vision ??= arch is "mistral5" or "museglimmer" && Json.Field(doc.RootElement, "gguf_kv") is JsonElement k2
                       && Json.Number(k2, arch + ".vision.block_count") > 0;
        }
        if (Read("tokenizer/chat_template.jinja", 4 << 20) is byte[] t) template = Encoding.UTF8.GetString(t);
        return new BasaltPackInfo(arch, protocol, template, sampling) { Vision = vision, Experts = sections.ContainsKey("experts") };
    }

    // ------------------------------------------------------------------ Denken

    /// <summary>
    /// Denkstufen je Modellfamilie, wie Basalt sie unterscheidet (serve/models/*.py, effort_level; Stand Basalt 0.8). Werte sind
    /// Basalts Anfrage-Namen (frontend.py, EFFORT); Basalt übersetzt sie in die Stufe der Vorlage. „Aus“ (enable_thinking = false)
    /// verstehen alle Familien. Default = Stufe ohne Angabe; null = nicht bekannt.
    /// </summary>
    private static (string[] Levels, string? Default)? FamilyLevels(string? arch, string? protocol) => arch switch
    {
        "qwen4exp" or "qwen35" or "qwen35moe" when protocol == "qwen4" => (new[] { "low", "high", "max" }, "high"),
        "qwen4exp" or "qwen35" or "qwen35moe" => (new[] { "low", "medium", "high" }, null),
        "deepseek41" => (new[] { "low", "high", "max" }, "high"),
        "ernie55" => (new[] { "low", "medium", "high" }, "high"),
        "glm5next" or "glm5-next" => (new[] { "low", "high", "max" }, "max"),
        "hy4flash" or "hy_v4_flash" => (new[] { "high", "max" }, null),
        "mistral5" => (new[] { "low", "high", "max" }, "high"),          // serve/models/mistral5.py: EFFORTS, Standard high
        "museglimmer" => (new[] { "low", "medium", "high", "max" }, null), // serve/models/museglimmer.py: max = xhigh der Vorlage
        "gemma4" => (Array.Empty<string>(), null),
        _ => null,
    };

    /// <summary>
    /// Auswahl „Denken“ für ein Basalt-Pack. Inkling 2 nimmt die Stufen seiner Vorlage (nur Namen, die Basalt annimmt);
    /// unbekannte Familie: nur Aus/An. FromBasalt = Stufen stammen aus Basalts Code statt aus einer Vorlage.
    /// </summary>
    public static (ThinkingInfo Info, bool FromBasalt) Thinking(BasaltPackInfo p)
    {
        if (p.Arch == "inkling2" && ChatTemplate.Analyze(p.Template) is { Known: true } t)
        {
            string[] accepted = { "minimal", "low", "medium", "high", "max" };
            var levels = t.Levels.Where(accepted.Contains).ToList();
            return (new ThinkingInfo(levels, levels.Contains(t.Default ?? "") ? t.Default : null, true, true, true), false);
        }
        if (FamilyLevels(p.Arch, p.Protocol) is (string[] lv, var def)) return (new ThinkingInfo(lv, def, true, true, true), true);
        if (p.Arch == null) return (ThinkingInfo.Unknown, false);
        return (new ThinkingInfo(Array.Empty<string>(), null, true, true, true), true);
    }

    // ------------------------------------------------------------------ Hilfen

    internal static async Task<(int Code, string Text)> RunAsync(string exe, string arguments, int ms)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Folder,
        };
        if (!OperatingSystem.IsWindows()) psi.Environment["LD_LIBRARY_PATH"] = Bin;
        using Process p = Process.Start(psi) ?? throw new Exception(exe + Lang.T("update.doesNotStart"));
        Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(ms);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
        string text = await o + "\n" + await e;
        return (p.HasExited ? p.ExitCode : -1, text);
    }
}
