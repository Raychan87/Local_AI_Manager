using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Ein Modell aus dem Katalog von FastFlowLM (von Hugging Face). Backend laut „flm list --json“: flm bzw. core = NPU,
/// oga-hipep = GPU (Radeon über hip-ep, nur Windows); null = unbekannt (dann entscheidet der Tag, siehe <see cref="Flm.IsGpu"/>).
/// </summary>
internal sealed record FlmModel(
    string Tag, string Family, string Size, string? Name, long Bytes, double Footprint, int Context,
    bool Vision, bool Think, bool Tools, IReadOnlyList<string> Labels, string? Url, string? Quant, string? Parameters,
    string? Base, bool Installed, string? Backend = null)
{
    /// <summary>Läuft auf der GPU (oga-hipep) statt auf der NPU.</summary>
    public bool Gpu => Flm.IsGpu(Tag, Backend);
}

/// <summary>
/// FastFlowLM, Teil 2: Katalog lesen („flm list --json“, sonst model_list.json neben flm), Modelle laden („flm pull“ mit
/// Fortschritt) und löschen („flm remove“). Für den Reiter „FastFlowLM“ im Modellfenster.
/// </summary>
internal static partial class Flm
{
    /// <summary>Zuletzt gelesener Katalog (null = noch nicht gelesen).</summary>
    public static List<FlmModel>? Catalog { get; private set; }

    public static FlmModel? Find(string? tag) =>
        tag == null ? null : Catalog?.FirstOrDefault(m => string.Equals(m.Tag, tag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Alle Modelle mit „geladen ja/nein“. Quelle: „flm list --json“ (Ausgabe für Rückfragen in Data/Logs/flm-list.json);
    /// fehlen dort Tags oder Angaben, ergänzt model_list.json aus dem Programmordner. Geladen: Feld installed bzw. „flm list --filter installed“.
    /// </summary>
    public static async Task<List<FlmModel>> ReadCatalogAsync()
    {
        if (Exe is not string exe) throw new Exception("FastFlowLM ist nicht installiert.");
        string raw = await RunAsync(exe, "list --json", 60000);
        try { await File.WriteAllTextAsync(Paths.Log("flm-list.json"), raw, new UTF8Encoding(false)); } catch { }

        // model_list.json: Familie → Größe → Angaben (bekanntes Format), dazu Name des HF-Repos → Tag
        var known = new Dictionary<string, FlmModel>(StringComparer.OrdinalIgnoreCase);
        if (ModelListFile(exe) is string listFile)
            try
            {
                using JsonDocument d = JsonDocument.Parse(await File.ReadAllTextAsync(listFile), Options);
                if (d.RootElement.TryGetProperty("models", out JsonElement map) && map.ValueKind == JsonValueKind.Object)
                    foreach (JsonProperty fam in map.EnumerateObject())
                        if (fam.Value.ValueKind == JsonValueKind.Object)
                            foreach (JsonProperty size in fam.Value.EnumerateObject())
                                if (size.Value.ValueKind == JsonValueKind.Object)
                                    known[fam.Name + ":" + size.Name] = FromEntry(size.Value, fam.Name + ":" + size.Name, false);
            }
            catch { }
        var byName = known.Values.Where(m => m.Name != null).GroupBy(m => m.Name!, StringComparer.OrdinalIgnoreCase)
                          .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<string, FlmModel>(StringComparer.OrdinalIgnoreCase);
        int start = raw.IndexOfAny(new[] { '{', '[' });
        if (start >= 0)
            try
            {
                using JsonDocument d = JsonDocument.Parse(raw[start..], Options);
                JsonElement root = d.RootElement;
                JsonElement models = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("models", out JsonElement mm) ? mm : root;
                if (models.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement e in models.EnumerateArray())
                    {
                        if (e.ValueKind != JsonValueKind.Object) continue;
                        string? tag = TagIn(e);
                        if (tag == null && Str(e, "name") is string n && byName.TryGetValue(n, out FlmModel? k)) tag = k.Tag;
                        if (tag == null && e.TryGetProperty("details", out JsonElement det) && Str(det, "family") is string f && Str(det, "parameter_size") is string ps)
                            tag = f + ":" + ps.ToLowerInvariant();
                        if (tag == null) continue;
                        bool inst = e.TryGetProperty("installed", out JsonElement ie) && ie.ValueKind == JsonValueKind.True;
                        FlmModel m = FromEntry(e, tag, inst);
                        // fehlende Angaben aus model_list.json
                        if (known.TryGetValue(tag, out FlmModel? k2))
                            m = m with
                            {
                                Name = m.Name ?? k2.Name, Bytes = m.Bytes > 0 ? m.Bytes : k2.Bytes, Footprint = m.Footprint > 0 ? m.Footprint : k2.Footprint,
                                Context = m.Context > 0 ? m.Context : k2.Context, Url = m.Url ?? k2.Url, Labels = m.Labels.Count > 0 ? m.Labels : k2.Labels,
                                Vision = m.Vision || k2.Vision, Think = m.Think || k2.Think, Tools = m.Tools || k2.Tools,
                                Quant = m.Quant ?? k2.Quant, Parameters = m.Parameters ?? k2.Parameters, Backend = m.Backend ?? k2.Backend,
                            };
                        result[tag] = m;
                    }
                }
                else if (models.ValueKind == JsonValueKind.Object)   // Format wie model_list.json
                    foreach (JsonProperty fam in models.EnumerateObject())
                        if (fam.Value.ValueKind == JsonValueKind.Object)
                            foreach (JsonProperty size in fam.Value.EnumerateObject())
                                if (size.Value.ValueKind == JsonValueKind.Object)
                                {
                                    string tag = fam.Name + ":" + size.Name;
                                    bool inst = size.Value.TryGetProperty("installed", out JsonElement ie) && ie.ValueKind == JsonValueKind.True;
                                    result[tag] = FromEntry(size.Value, tag, inst);
                                }
            }
            catch (JsonException) { }
        foreach (FlmModel k in known.Values) result.TryAdd(k.Tag, k);

        // geladen: zusätzlich „flm list --filter installed“ (falls das JSON kein Feld installed hat)
        List<string> installed = await ReadAsync() ?? new();
        var set = installed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string t in installed) result.TryAdd(t, Bare(t, true));
        Catalog = result.Values.Select(m => set.Contains(m.Tag) && !m.Installed ? m with { Installed = true } : m)
                        .OrderBy(m => m.Family, StringComparer.OrdinalIgnoreCase).ThenBy(m => SizeNumber(m.Size)).ThenBy(m => m.Size)
                        .ToList();
        return Catalog;
    }

    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    private static FlmModel Bare(string tag, bool installed)
    {
        (string fam, string size) = Split(tag);
        return new FlmModel(tag, fam, size, null, 0, 0, 0, false, false, false, Array.Empty<string>(), null, null, null, null, installed);
    }

    private static (string Family, string Size) Split(string tag)
    {
        int i = tag.LastIndexOf(':');
        return i > 0 ? (tag[..i], tag[(i + 1)..]) : (tag, "");
    }

    /// <summary>„4b“ → 4, „1.8b“ → 1,8, „270m“ → 0,27 – zum Sortieren der Größen.</summary>
    private static double SizeNumber(string size)
    {
        Match m = Regex.Match(size, @"(\d+(?:\.\d+)?)\s*([mb])?", RegexOptions.IgnoreCase);
        if (!m.Success) return double.MaxValue;
        double v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value.Equals("m", StringComparison.OrdinalIgnoreCase) ? v / 1000 : v;
    }

    private static string? TagIn(JsonElement e)
    {
        foreach (string key in new[] { "tag", "model", "id", "name", "model_name" })
            if (Str(e, key) is string t && TagForm.IsMatch(t)) return t;
        return null;
    }

    private static string? Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static bool Flag(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.True;

    private static double Num(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static FlmModel FromEntry(JsonElement e, string tag, bool installed)
    {
        (string fam, string size) = Split(tag);
        JsonElement det = e.TryGetProperty("details", out JsonElement d) && d.ValueKind == JsonValueKind.Object ? d : default;
        var labels = new List<string>();
        if (e.TryGetProperty("label", out JsonElement l) && l.ValueKind == JsonValueKind.Array)
            labels.AddRange(l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
        bool vision = Flag(e, "vlm") || labels.Contains("vision", StringComparer.OrdinalIgnoreCase);
        bool think = Flag(det, "think") || labels.Contains("reasoning", StringComparer.OrdinalIgnoreCase);
        bool tools = Flag(e, "tools") || labels.Contains("tool-calling", StringComparer.OrdinalIgnoreCase);
        string? url = Str(e, "url");
        // „…/resolve/zweig“ → Seite des Repos
        if (url != null) url = Regex.Replace(url, @"/(resolve|tree|blob)/.*$", "");
        string? name = Str(e, "name");
        if (name != null && TagForm.IsMatch(name)) name = null;   // Tag statt Repo-Name
        return new FlmModel(tag, fam, size, name, (long)Num(e, "size"), Num(e, "footprint"), (int)Num(e, "default_context_length"),
                            vision, think, tools, labels, url, Str(det, "quantization_level"), Str(det, "parameter_size"),
                            Str(e, "base_model"), installed, Str(e, "backend"));
    }

    /// <summary>model_list.json im Programmordner von FastFlowLM (bzw. in share/…), null = nicht gefunden.</summary>
    private static string? ModelListFile(string exe)
    {
        string? dir = Path.GetDirectoryName(exe);
        if (dir == null) return null;
        string? parent = Path.GetDirectoryName(dir);
        var candidates = new List<string> { Path.Combine(dir, "model_list.json") };
        if (parent != null)
            candidates.AddRange(new[]
            {
                Path.Combine(parent, "model_list.json"), Path.Combine(parent, "share", "flm", "model_list.json"),
                Path.Combine(parent, "share", "fastflowlm", "model_list.json"), Path.Combine(parent, "lib", "flm", "model_list.json"),
            });
        candidates.AddRange(new[] { "/opt/fastflowlm/model_list.json", "/opt/fastflowlm/share/flm/model_list.json", "/usr/share/flm/model_list.json", "/usr/share/fastflowlm/model_list.json" });
        if (candidates.FirstOrDefault(File.Exists) is string hit) return hit;
        try
        {
            // eine Ebene tiefer suchen (z. B. „…\flm\share\model_list.json“)
            foreach (string root in new[] { dir, parent }.OfType<string>())
                if (Directory.GetFiles(root, "model_list.json", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                    .FirstOrDefault() is string f) return f;
        }
        catch { }
        return null;
    }

    // ------------------------------------------------------------------ laden, löschen

    /// <summary>
    /// „flm pull tag“ mit Fortschritt (Text, Anteil 0–1 der aktuellen Datei; −1 = unbekannt). Über den Proxy des Systems.
    /// Abbrechen beendet flm; halb geladene Dateien (.part) setzt der nächste Versuch fort. Protokoll: Data/Logs/flm-pull.log.
    /// </summary>
    public static async Task PullAsync(string tag, IProgress<(string Text, double Share)> progress, CancellationToken ct)
    {
        if (Exe is not string exe) throw new Exception("FastFlowLM ist nicht installiert.");
        var psi = Start(exe, "pull", tag);
        if (SystemProxy() is string proxy)
        {
            psi.Environment["HTTPS_PROXY"] = psi.Environment["HTTP_PROXY"] = proxy;
            psi.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
        }
        using var log = new StreamWriter(Paths.Log("flm-pull.log"), true, new UTF8Encoding(false));
        await log.WriteLineAsync($"{DateTime.Now:dd.MM.yyyy HH:mm:ss}  flm pull {tag}");
        using Process p = Process.Start(psi) ?? throw new Exception("flm startet nicht");
        string file = "", last = "";
        object gate = new();
        void Line(string raw) { lock (gate) LineCore(raw); }
        void LineCore(string raw)
        {
            string t = Regex.Replace(raw, @"\x1B\[[0-9;?]*[A-Za-z]", "").Trim();
            if (t.Length == 0) return;
            string text = Regex.Replace(t, @"^\[FLM\]\s*", "");
            Match f = Regex.Match(text, @"Downloading\s+(\d+)/(\d+):\s*(.+)$");
            Match pct = Regex.Match(text, @"Downloading:\s*([\d.]+)%\s*\(([\d.]+)\s*MB\s*/\s*([\d.]+)\s*MB\)");
            if (f.Success) file = $"Datei {f.Groups[1].Value}/{f.Groups[2].Value} ({f.Groups[3].Value.Trim()})";
            else if (!pct.Success) { log.WriteLine(t); last = text; }
            if (pct.Success)
            {
                double share = double.Parse(pct.Groups[1].Value, CultureInfo.InvariantCulture) / 100;
                double now = double.Parse(pct.Groups[2].Value, CultureInfo.InvariantCulture), all = double.Parse(pct.Groups[3].Value, CultureInfo.InvariantCulture);
                progress.Report(($"lade {tag} – {file}: {share * 100:0.0} % ({now:N0} von {all:N0} MB)", share));
            }
            else progress.Report(($"{tag}: {text}", -1));
        }
        Task errTask = Task.Run(async () =>
        {
            string? z;
            while ((z = await p.StandardError.ReadLineAsync()) != null) Line(z);
        });
        using (ct.Register(() => { try { p.Kill(true); } catch { } }))
        {
            // stdout zeichenweise: der Fortschritt überschreibt die Zeile mit \r
            var buf = new char[4096];
            var sb = new StringBuilder();
            int n;
            while ((n = await p.StandardOutput.ReadAsync(buf, 0, buf.Length)) > 0)
                for (int i = 0; i < n; i++)
                {
                    char c = buf[i];
                    if (c is '\r' or '\n') { Line(sb.ToString()); sb.Clear(); }
                    else sb.Append(c);
                }
            Line(sb.ToString());
            await errTask;
            await p.WaitForExitAsync(CancellationToken.None);
        }
        ct.ThrowIfCancellationRequested();
        await log.WriteLineAsync($"Ende (Code {p.ExitCode})");
        if (p.ExitCode != 0) throw new Exception($"FastFlowLM konnte {tag} nicht laden: {(last.Length > 0 ? last : "Code " + p.ExitCode)} – Protokoll: Data/Logs/flm-pull.log");
        await ReadAsync();
        if (Catalog != null) Catalog = Catalog.Select(m => string.Equals(m.Tag, tag, StringComparison.OrdinalIgnoreCase) ? m with { Installed = true } : m).ToList();
    }

    /// <summary>„flm remove tag“ (Modelldateien löschen). Fragt flm nach, wird mit „y“ bestätigt.</summary>
    public static async Task RemoveModelAsync(string tag)
    {
        if (Exe is not string exe) throw new Exception("FastFlowLM ist nicht installiert.");
        var psi = Start(exe, "remove", tag);
        psi.RedirectStandardInput = true;
        using Process p = Process.Start(psi) ?? throw new Exception("flm startet nicht");
        try { await p.StandardInput.WriteLineAsync("y"); p.StandardInput.Close(); } catch { }
        Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(60000);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
        string text = (await o + "\n" + await e).Trim();
        int removeCode = p.HasExited ? p.ExitCode : -1;
        (removeCode == 0 ? (Action<string>)ManagerLog.Info : ManagerLog.Write)($"flm remove {tag}: Code {removeCode} {Regex.Replace(text, @"\s+", " ")}");
        await ReadAsync();
        if (Installed?.Contains(tag, StringComparer.OrdinalIgnoreCase) == true)
            throw new Exception($"FastFlowLM hat {tag} nicht gelöscht: {(text.Length > 0 ? text.Split('\n')[^1] : "ohne Meldung")}");
        if (Catalog != null) Catalog = Catalog.Select(m => string.Equals(m.Tag, tag, StringComparison.OrdinalIgnoreCase) ? m with { Installed = false } : m).ToList();
    }

    private static ProcessStartInfo Start(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        psi.Environment["FLM_DISABLE_UPDATE_CHECK"] = "1";
        return psi;
    }
}
