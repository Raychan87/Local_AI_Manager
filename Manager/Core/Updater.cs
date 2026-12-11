using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

internal enum Tool { LlamaSwap, LlamaCpp, ComfyUI, Ffmpeg, Strata, ExLlama, Flm, SearXng }

/// <summary>Previous = Version der alten Version (…_alt), die sich zurückspielen lässt; null = keine bzw. unbekannt.</summary>
internal sealed record VersionRow(Tool Tool, string Name, string? Installed, string? IsNew, string? Error, string? Previous = null);

/// <summary>
/// Versionen von llama-swap, llama.cpp, ComfyUI, ffmpeg, Strata, exllamav3 und FastFlowLM ermitteln, mit GitHub vergleichen, aktualisieren –
/// und fehlende Teile neu installieren. Pflicht ist nur llama-swap, der Rest ist optional.
/// Vor jedem Update werden die betroffenen Modelle entladen bzw. llama-swap beendet.
/// </summary>
internal sealed partial class Updater : IDisposable
{
    private readonly HttpClient gh = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HttpClient dl = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly Dictionary<Tool, VersionRow> state = new();
    private bool checking;

    public Tool? Running { get; private set; }
    public string? ProgressInfo { get; private set; }
    public DateTime CheckedAt { get; private set; } = DateTime.MinValue;

    private static readonly (Tool W, string Name, string Repo)[] Items =
    {
        (Tool.LlamaSwap, "llama-swap", "mostlygeek/llama-swap"),
        (Tool.LlamaCpp, "llama.cpp", "ggml-org/llama.cpp"),
        (Tool.ComfyUI, "ComfyUI", "comfyanonymous/ComfyUI"),
        (Tool.Ffmpeg, "ffmpeg", "GyanD/codexffmpeg"),
        (Tool.Strata, "Strata", "Niko1221/Strata"),
        (Tool.ExLlama, "exllamav3", "theroyallab/tabbyAPI"),   // über TabbyAPI; Version = die von TabbyAPI vorgegebene exllamav3
        (Tool.Flm, "FastFlowLM", Flm.Repo),                      // NPU von AMD Ryzen AI (XDNA2)
        (Tool.SearXng, "SearXNG", "searxng/searxng"),            // Websuche für den Chat; keine Releases, Stand = Commit
    };

    public static IEnumerable<Tool> All => Items.Select(x => x.W);
    public static bool Required(Tool w) => w is Tool.LlamaSwap;
    /// <summary>ffmpeg: Windows in Tools\ffmpeg (vom Manager geladen), Linux aus dem Systempaket (im PATH).</summary>
    private static string? FfmpegExe => OperatingSystem.IsWindows()
        ? Path.Combine(Paths.Root, "Tools", "ffmpeg", "bin", "ffmpeg.exe")
        : Setup.FindInPath("ffmpeg");
    private static string WorkFolder => Path.Combine(Paths.Root, "Tools", "_installation");   // gleiche Platte wie Tools\: Verschieben statt Kopieren

    /// <summary>Kann der Manager das Teil selbst installieren? (Linux: ffmpeg kommt aus dem Systempaket.)</summary>
    public static bool Installable(Tool w) => OperatingSystem.IsWindows() || w != Tool.Ffmpeg;

    /// <summary>
    /// Passt das Teil zur Hardware? exllamav3 und ComfyUI Portable (Windows) brauchen NVIDIA, FastFlowLM eine NPU der Generation
    /// XDNA2 (AMD Ryzen AI 300/400). Nicht passende Teile bietet der Manager nicht an; installierte zeigt er trotzdem.
    /// </summary>
    public static bool Available(Tool w) => w switch
    {
        Tool.ExLlama => Hardware.HasNvidia,
        Tool.ComfyUI => !OperatingSystem.IsWindows() || Hardware.HasNvidia,
        Tool.Flm => Hardware.NpuForFlm,
        _ => true,
    };

    /// <summary>Anbieten bzw. anzeigen: passt zur Hardware oder ist schon installiert.</summary>
    public static bool Shown(Tool w) => Available(w) || Exists(w);

    /// <summary>Schnelle Prüfung ohne Programmstart: ist das Teil installiert?</summary>
    public static bool Exists(Tool w) => w switch
    {
        Tool.LlamaSwap => File.Exists(SwapClient.Exe),
        Tool.LlamaCpp => Setup.LlamaCppPresent(),
        Tool.ComfyUI => Setup.ComfyPresent(),
        Tool.Ffmpeg => FfmpegExe is string f && File.Exists(f),
        Tool.Strata => Setup.StrataPresent(),
        Tool.ExLlama => Setup.TabbyPresent(),
        Tool.Flm => Flm.Present(),
        Tool.SearXng => SearXng.Present(),
        _ => false,
    };

    /// <summary>Kurzbeschreibung für den Einrichtungsdialog.</summary>
    public static string Description(Tool w) => OperatingSystem.IsWindows()
        ? w switch
        {
            Tool.LlamaSwap => $"schaltet die Modelle um (Port {SwapClient.Port}) – Pflicht, ca. 20 MB",
            Tool.LlamaCpp => $"führt GGUF-Modelle aus ({LlamaVariantText}) – ca. {(Hardware.WantedBackend == LlamaBackend.Cuda ? 600 : 60)} MB",
            Tool.ComfyUI => "Bilder erzeugen, für den Bild-MCP – ca. 2 GB Download, entpackt ca. 6 GB",
            Tool.Ffmpeg => "für animierte WEBM-Sticker – ca. 115 MB",
            Tool.Strata => "schnelle Code-/Agent-Modelle, wird fest installiert; Modell danach selbst einrichten (docs\\install-windows.de.md, Schritt 4)",
            Tool.ExLlama => "führt EXL3-Modelle aus (nur NVIDIA) – TabbyAPI mit eigener Python-Umgebung (PyTorch mit CUDA) per uv, Konsolenfenster, ca. 6 GB",
            Tool.Flm => "kleine Sprachmodelle auf der NPU (AMD Ryzen AI) – Installationsprogramm von FastFlowLM, fragt nach Administratorrechten; " +
                        "Modelle danach über „NPU-Modelle …“ laden",
            Tool.SearXng => SearXngText,
            _ => "",
        }
        : w switch
        {
            Tool.LlamaSwap => $"schaltet die Modelle um (Port {SwapClient.Port}) – Pflicht, ca. 20 MB",
            Tool.LlamaCpp => $"führt GGUF-Modelle aus ({LlamaVariantText}) – ca. {(Hardware.WantedBackend == LlamaBackend.Cuda ? 600 : 60)} MB",
            Tool.ComfyUI => "Bilder erzeugen, für den Bild-MCP – per git mit eigener Python-Umgebung (PyTorch mit CUDA), ca. 6 GB; braucht git und python3-venv",
            Tool.Ffmpeg => "für animierte WEBM-Sticker – Systempaket: sudo apt install ffmpeg",
            Tool.Strata => "schnelle Code-/Agent-Modelle, Installation mit dem install.sh von Strata (Terminalfenster); Modell danach selbst einrichten",
            Tool.ExLlama => "führt EXL3-Modelle aus (nur NVIDIA) – TabbyAPI mit eigener Python-Umgebung (PyTorch mit CUDA) per uv, Terminalfenster, ca. 6 GB",
            Tool.Flm => "kleine Sprachmodelle auf der NPU (AMD Ryzen AI) – NPU-Treiber (amdxdna, XRT) und FastFlowLM per apt, Terminalfenster mit sudo; " +
                        "Modelle danach über „NPU-Modelle …“ laden",
            Tool.SearXng => SearXngText,
            _ => "",
        };

    private static string SearXngText =>
        $"Websuche für den Local AI Chat (fragt mehrere Suchmaschinen ab, ohne Konto) – eigene Python-Umgebung per uv, läuft mit dem Manager " +
        $"auf Port {SearXng.Port}; das Notebook nutzt es mit dem API-Key. Ca. 150 MB";

    /// <summary>„CUDA 13“, „CUDA 13 oder 12 je nach Treiber“, „Vulkan für AMD Radeon 860M“, „nur Prozessor“ – für den Einrichtungsdialog.</summary>
    private static string LlamaVariantText => Hardware.WantedBackend switch
    {
        LlamaBackend.Cuda => OperatingSystem.IsWindows() ? "CUDA 13" : "CUDA 13 oder 12 je nach Treiber",
        LlamaBackend.Vulkan => "Vulkan" + (Hardware.Gpus.FirstOrDefault(g => !g.Nvidia) is GpuDevice g ? " für " + g.Name : ""),
        _ => "nur Prozessor, keine passende Grafik erkannt",
    };

    /// <summary>Text für das Modellfenster: welche Builds es gibt und welcher auf diesem PC geladen wird.</summary>
    public static string LlamaBuildText =>
        "Der Manager wählt den Build nach der Hardware – CUDA für NVIDIA, Vulkan für AMD und Intel, sonst nur für den Prozessor – " +
        $"und lädt ihn von GitHub. Auf diesem PC: {LlamaVariantText}, ca. {(Hardware.WantedBackend == LlamaBackend.Cuda ? 600 : 60)} MB.";

    public Updater()
    {
        gh.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Local_AI_Manager", "1.0"));
        gh.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        dl.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Local_AI_Manager", "1.0"));
    }

    public void Dispose()
    {
        gh.Dispose();
        dl.Dispose();
    }

    public IReadOnlyList<VersionRow> Lines =>
        Items.Where(x => Shown(x.W))
             .Select(x => state.TryGetValue(x.W, out VersionRow? z) ? z : new VersionRow(x.W, x.Name, null, null, null)).ToList();

    public string GetName(Tool w) => ToolName(w);
    public static string ToolName(Tool w) => Items.First(x => x.W == w).Name;

    /// <summary>GitHub-Seite des Werkzeugs (Klick auf den Namen im Statusfenster). exllamav3: das Projekt selbst, nicht TabbyAPI.</summary>
    public static string RepoUrl(Tool w) =>
        "https://github.com/" + (w == Tool.ExLlama ? "turboderp-org/exllamav3" : Items.First(x => x.W == w).Repo);

    // ------------------------------------------------------------------ Pruefen

    public async Task CheckAsync()
    {
        if (checking || Running != null) return;
        checking = true;
        try
        {
            string? llamaWanted = null;   // llama.cpp: passende Variante (CUDA/Vulkan/CPU), falls eine andere installiert ist
            if (Exists(Tool.LlamaCpp))
            {
                string want = (await LlamaVariantAsync()).Key;
                if (InstalledLlamaVariant() is string have && have != want) llamaWanted = want;
            }
            foreach (var (w, name, repo) in Items)
            {
                if (!Shown(w)) continue;
                string? inst = null, updated = null, error = null, latest = null;
                try { inst = await InstalledAsync(w); } catch (Exception ex) { error = ex.Message; }
                if (!Installable(w)) { state[w] = new VersionRow(w, name, inst, null, error); continue; }   // Systempaket
                string? previous = RollbackSource(w) is string source ? await PreviousVersionAsync(w, source) : null;
                try
                {
                    // "latest" = stabiler Release (bei llama.cpp v1.x, nicht die taeglichen bNNNNN-Builds);
                    // exllamav3: die Version, die TabbyAPI gerade vorgibt (TabbyAPI selbst hat keine Releases)
                    string? tag = w switch
                    {
                        Tool.ExLlama => await ExLlama.LatestAsync(gh),
                        Tool.SearXng => (await SearXngLatestAsync()).Version,
                        _ => (await ReleaseAsync(repo))?.Tag,
                    };
                    latest = tag;
                    // SearXNG: jeder neue Commit ist ein neuer Stand (Datum allein reicht nicht, es gibt mehrere am Tag)
                    bool oldBuild = w == Tool.LlamaCpp && inst != null && inst.StartsWith('b');
                    if (w == Tool.SearXng) { if (tag != null && tag != inst) updated = tag; }
                    else if (tag != null && (inst == null || oldBuild || Compare(tag, inst) > 0)) updated = tag;
                    // andere Variante nötig (z. B. CUDA installiert, aber nur AMD-Grafik da): als Update anbieten
                    if (w == Tool.LlamaCpp && tag != null && llamaWanted != null) updated = $"{tag} {VariantLabel(llamaWanted)}";
                }
                catch (Exception ex) { error ??= "GitHub: " + ex.Message; }
                state[w] = new VersionRow(w, name, inst, updated, error, previous);
                // Ergebnis ins Protokoll: mit Fehler sofort (z. B. GitHub antwortet nicht), sonst nur als Vorgeschichte im Speicher
                (error != null ? (Action<string>)ManagerLog.Write : ManagerLog.Info)($"Versionen: {name} installiert {inst ?? "–"}, GitHub {latest ?? "–"}" +
                                 (updated != null ? $" → Update {updated}" : "") + (error != null ? $" – Fehler: {error}" : ""));
            }
            await CheckProgramsAsync();   // eigene Programme (Manager, Chat, Translate)
            CheckedAt = DateTime.Now;
        }
        finally { checking = false; }
    }

    private static async Task<string?> InstalledAsync(Tool w)
    {
        Match m;
        switch (w)
        {
            case Tool.LlamaSwap: return await SwapVersionAsync(SwapClient.Exe);
            case Tool.LlamaCpp: return await LlamaServerVersionAsync(Path.Combine(Paths.LlamaCpp, Platform.Exe("llama-server")));
            case Tool.ComfyUI: return await ComfyVersionAsync(Paths.ComfyUI);
            case Tool.Ffmpeg: return FfmpegExe is string ff ? await FfmpegVersionAsync(ff) : null;

            case Tool.Strata:
                if (!Setup.StrataPresent()) return null;
                string c = await OutputAsync(Platform.Shell("strata --version"));
                m = Regex.Match(c, @"(\d+\.\d+\.\d+)");
                return m.Success ? "v" + m.Groups[1].Value : null;

            case Tool.ExLlama:
                return Setup.TabbyPresent() ? ExLlama.InstalledVersion() ?? "?" : null;

            case Tool.Flm:
                return Flm.Present() ? await Flm.VersionAsync() ?? "?" : null;

            case Tool.SearXng:
                return SearXng.Present() ? SearXng.InstalledVersion() ?? "?" : null;
        }
        return null;
    }

    // Versionen aus einer bestimmten Datei bzw. einem Ordner – für die installierte und für die alte Version (…_alt)

    private static async Task<string?> SwapVersionAsync(string exe)
    {
        if (!File.Exists(exe)) return null;
        string a = await OutputAsync(exe, "--version");
        Match m = Regex.Match(a, @"version[:\s]+v?(\d+(?:\.\d+)*)", RegexOptions.IgnoreCase);
        if (!m.Success) m = Regex.Match(a, @"\bv?(\d+(?:\.\d+)+|\d{2,})\b");
        return m.Success ? "v" + m.Groups[1].Value : null;
    }

    private static async Task<string?> LlamaServerVersionAsync(string server)
    {
        if (!File.Exists(server)) return null;
        string b = await OutputAsync(server, "--version");
        // neu: "version: 1.0.0 (build 12360, commit abc)"   alt: "version: 7123 (abc123)"
        Match m = Regex.Match(b, @"(?m)^\s*version:\s*v?(\d+\.\d+\.\d+)\s*\(build\s*(\d+)", RegexOptions.IgnoreCase);
        if (m.Success) return $"v{m.Groups[1].Value} (b{m.Groups[2].Value})";
        m = Regex.Match(b, @"(?m)^\s*version:\s*v?(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase);
        if (m.Success) return "v" + m.Groups[1].Value;
        m = Regex.Match(b, @"(?m)^\s*version:\s*b?(\d+)\s*\(", RegexOptions.IgnoreCase);
        return m.Success ? "b" + m.Groups[1].Value : null;
    }

    /// <summary>ComfyUI-Version aus &lt;Ordner&gt;\ComfyUI\comfyui_version.py (Ordner = Tools\ComfyUI bzw. ComfyUI_alt_…).</summary>
    private static async Task<string?> ComfyVersionAsync(string folder)
    {
        string py = Path.Combine(folder, "ComfyUI", "comfyui_version.py");
        if (!File.Exists(py)) return null;
        Match m = Regex.Match(await File.ReadAllTextAsync(py), "__version__\\s*=\\s*\"([^\"]+)\"");
        return m.Success ? "v" + m.Groups[1].Value : null;
    }

    private static async Task<string?> FfmpegVersionAsync(string exe)
    {
        if (!File.Exists(exe)) return null;
        Match m = Regex.Match(await OutputAsync(exe, "-version"), @"ffmpeg version n?(\d+(?:\.\d+)*)");
        return m.Success ? m.Groups[1].Value : null;
    }

    private sealed record Release(string Tag, string Text, List<(string Name, string Url, long Size)> Files);

    private Task<Release?> ReleaseAsync(string repo) => ReleaseAsync(repo, "latest");

    private async Task<Release?> ReleaseAsync(string repo, string which)
    {
        string path = which == "latest" ? "releases/latest" : "releases/tags/" + Uri.EscapeDataString(which);
        string text = await gh.GetStringAsync($"https://api.github.com/repos/{repo}/{path}");
        using JsonDocument doc = JsonDocument.Parse(text);
        string? tag = Json.Text(doc.RootElement, "tag_name");
        if (tag == null) return null;
        var files = new List<(string, string, long)>();
        if (Json.Field(doc.RootElement, "assets") is JsonElement arr && arr.ValueKind == JsonValueKind.Array)
            foreach (JsonElement a in arr.EnumerateArray())
                files.Add((Json.Text(a, "name") ?? "", Json.Text(a, "browser_download_url") ?? "",
                             (long)(Json.Number(a, "size") ?? 0)));
        return new Release(tag, Json.Text(doc.RootElement, "body") ?? "", files);
    }

    /// <summary>Versionen vergleichen: nur die Zahlen zaehlen (v0.47.0, b7123, v205).</summary>
    public static int Compare(string a, string b)
    {
        int[] x = Regex.Matches(a, @"\d+").Select(m => int.Parse(m.Value)).ToArray();
        int[] y = Regex.Matches(b, @"\d+").Select(m => int.Parse(m.Value)).ToArray();
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int u = i < x.Length ? x[i] : 0, v = i < y.Length ? y[i] : 0;
            if (u != v) return u.CompareTo(v);
        }
        return 0;
    }

    // ------------------------------------------------------------------ Aktualisieren

    /// <summary>
    /// Aktualisiert ein Werkzeug bzw. installiert es, wenn es fehlt. null = erfolgreich, sonst Fehlertext.
    /// swapStarten: danach llama-swap (neu) starten. Der Einrichtungsdialog installiert mehrere Teile und startet erst am Ende.
    /// </summary>
    public async Task<string?> RefreshAsync(Tool w, SwapClient swap, bool startSwap = true)
    {
        if (Running != null) return "Es läuft schon ein Update.";
        Running = w;
        bool updated = !Exists(w);
        try
        {
            switch (w)
            {
                case Tool.LlamaSwap: await LlamaSwapAsync(swap, startSwap); break;
                case Tool.LlamaCpp: await LlamaCppAsync(swap, startSwap); break;
                case Tool.ComfyUI: if (updated) await InstallComfyAsync(); else await ComfyAsync(swap); break;
                case Tool.Ffmpeg:
                    if (!Installable(w)) throw new Exception("ffmpeg kommt unter Linux aus dem Systempaket: sudo apt install ffmpeg");
                    await FfmpegAsync();
                    break;
                case Tool.Strata: if (updated) await InstallStrataAsync(); else await StrataAsync(swap); break;
                case Tool.ExLlama: await TabbyAsync(swap, updated); break;
                case Tool.Flm: await FlmAsync(swap, updated); break;
                case Tool.SearXng: await SearXngAsync(updated); break;
            }
            // Neu installiertes ComfyUI/Strata/exllamav3 (und llama.cpp ohne Neustart): llama-swap neu starten,
            // damit deren Modelle nicht mehr ausgeblendet sind
            if (updated && startSwap && (w is Tool.ComfyUI or Tool.Strata or Tool.ExLlama or Tool.Flm) && File.Exists(SwapClient.Exe))
            {
                ProgressInfo = "starte llama-swap neu …";
                await StopAllAsync(swap);
                SwapClient.Launch();
            }
            return null;
        }
        catch (Exception ex) { return ex.Message; }
        finally
        {
            Running = null;
            ProgressInfo = null;
            CheckedAt = DateTime.MinValue;   // danach neu pruefen
        }
    }

    private async Task LlamaSwapAsync(SwapClient swap, bool start)
    {
        Release rel = await ReleaseAsync("mostlygeek/llama-swap") ?? throw new Exception("kein Release gefunden");
        // Windows: …_windows_amd64.zip, Linux: …_linux_amd64.tar.gz
        var file = OperatingSystem.IsWindows()
            ? rel.Files.FirstOrDefault(d => d.Name.Contains("windows_amd64") && d.Name.EndsWith(".zip"))
            : rel.Files.FirstOrDefault(d => d.Name.Contains("linux_amd64") && d.Name.EndsWith(".tar.gz"));
        if (file.Url == null) throw new Exception($"keine {(OperatingSystem.IsWindows() ? "Windows" : "Linux")}-Datei im Release " + rel.Tag);
        string archive = await LoadAsync(file.Url, file.Name, file.Size);
        string tmp = Extract(archive);
        string exeName = Platform.Exe("llama-swap");
        string updated = Directory.GetFiles(tmp, exeName, SearchOption.AllDirectories).FirstOrDefault()
                     ?? throw new Exception(exeName + " nicht im Archiv");

        ProgressInfo = "beende llama-swap …";
        await StopAllAsync(swap);
        string target = SwapClient.Exe;
        Directory.CreateDirectory(Paths.SwapFolder);
        if (File.Exists(target)) File.Copy(target, target + ".alt", true);          // Sicherung der alten Version
        File.Copy(updated, target, true);
        foreach (string f in Directory.GetFiles(Path.GetDirectoryName(updated)!))   // Lizenz und Hinweise mitnehmen
            if (!string.Equals(Path.GetFileName(f), exeName, StringComparison.OrdinalIgnoreCase))
                File.Copy(f, Path.Combine(Paths.SwapFolder, Path.GetFileName(f)), true);
        Directory.Delete(tmp, true);
        if (!start) return;
        ProgressInfo = "starte llama-swap …";
        SwapClient.Launch();
    }

    private async Task LlamaCppAsync(SwapClient swap, bool start)
    {
        Release rel = await ReleaseAsync("ggml-org/llama.cpp") ?? throw new Exception("kein Release gefunden");
        // Stabile Releases (v1.x) haben oft keine fertigen Programme, sondern verweisen auf den passenden
        // Build (bNNNNN). Dann die Dateien aus diesem Build nehmen.
        string system = OperatingSystem.IsWindows() ? "win" : "ubuntu";
        if (!rel.Files.Any(d => d.Name.Contains($"-bin-{system}-")))
        {
            Match b = Regex.Match(rel.Text, @"\bb(\d{4,6})\b");
            if (b.Success)
            {
                ProgressInfo = $"suche Build b{b.Groups[1].Value} …";
                Release? build = await ReleaseAsync("ggml-org/llama.cpp", "b" + b.Groups[1].Value);
                if (build != null) rel = build with { Tag = $"{rel.Tag} (b{b.Groups[1].Value})" };
            }
        }
        // Windows: wie installiert CUDA 13, x64 (+ passende CUDA-Laufzeit).
        // Linux: nach Treiber – CUDA 13 bzw. 12 (+ CUDA-Laufzeit), ohne NVIDIA-Treiber Vulkan.
        (string mainPattern, string? cudartPattern, string variant, string variantKey) = await LlamaVariantAsync();
        var main = rel.Files.Where(d => Regex.IsMatch(d.Name, mainPattern)).OrderByDescending(d => d.Name).FirstOrDefault();
        var cudart = cudartPattern == null ? default
            : rel.Files.Where(d => Regex.IsMatch(d.Name, cudartPattern)).OrderByDescending(d => d.Name).FirstOrDefault();
        if (main.Url == null)
            throw new Exception($"Im Release {rel.Tag} gibt es keinen Build „{variant}“. Dateien: "
                                + string.Join(", ", rel.Files.Select(d => d.Name).Where(n => n.Contains(system)).Take(8)));
        string archive1 = await LoadAsync(main.Url, main.Name, main.Size);
        string? archive2 = cudart.Url != null ? await LoadAsync(cudart.Url, cudart.Name, cudart.Size) : null;

        ProgressInfo = "beende llama-swap …";
        await StopAllAsync(swap);
        foreach (Process p in Process.GetProcessesByName("llama-server")) { Platform.Terminate(p, 3000); p.Dispose(); }
        await Task.Delay(1500);

        string folder = Paths.LlamaCpp;
        string old = folder + "_alt";
        string updated = folder + "_neu";
        string serverName = Platform.Exe("llama-server");
        if (Directory.Exists(updated)) Directory.Delete(updated, true);
        ProgressInfo = "entpacke llama.cpp …";
        ExtractTo(archive1, updated);
        // Die Linux-Archive enthalten einen Unterordner: das Programm samt Bibliotheken nach oben holen
        string? server = Directory.GetFiles(updated, serverName, SearchOption.AllDirectories).FirstOrDefault();
        if (server == null) throw new Exception(serverName + " fehlt im neuen Build, alte Version bleibt");
        string binFolder = Path.GetDirectoryName(server)!;
        if (!string.Equals(binFolder, updated, StringComparison.Ordinal))
        {
            string moved = updated + "_bin";
            if (Directory.Exists(moved)) Directory.Delete(moved, true);
            Directory.Move(binFolder, moved);
            Directory.Delete(updated, true);
            Directory.Move(moved, updated);
        }
        if (archive2 != null)
        {
            if (OperatingSystem.IsWindows()) ExtractTo(archive2, updated);
            else
            {
                // CUDA-Laufzeit (libcudart, libcublas …) neben llama-server legen, egal in welchem Unterordner sie liegt
                string rt = updated + "_cudart";
                if (Directory.Exists(rt)) Directory.Delete(rt, true);
                ExtractTo(archive2, rt);
                foreach (string f in Directory.GetFiles(rt, "*", SearchOption.AllDirectories))
                    File.Move(f, Path.Combine(updated, Path.GetFileName(f)), true);
                Directory.Delete(rt, true);
            }
        }
        if (Directory.Exists(folder))
        {
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(folder, old);                // Sicherung: llama.cpp_alt
        }
        Directory.Move(updated, folder);
        try { File.WriteAllText(Path.Combine(folder, VariantFile), variantKey); } catch { }   // für den Vergleich beim nächsten Prüfen
        File.Delete(archive1);
        if (archive2 != null) File.Delete(archive2);
        if (!start) return;
        ProgressInfo = "starte llama-swap …";
        SwapClient.Launch();
    }

    /// <summary>
    /// Welcher llama.cpp-Build: Muster für das Hauptarchiv, für die CUDA-Laufzeit (null = keine) und ein Name für Meldungen.
    /// </summary>
    /// <summary>
    /// Passender llama.cpp-Build: NVIDIA → CUDA (Windows 13, Linux 13 bzw. 12 je nach Treiber, dazu die CUDA-Laufzeit),
    /// andere Grafik (AMD, Intel) → Vulkan, ohne Grafik → CPU. Die Wahl in den Einstellungen geht vor.
    /// Key wird in Tools/llama.cpp/local-ai-variante.txt gemerkt.
    /// </summary>
    private static async Task<(string Main, string? Cudart, string Name, string Key)> LlamaVariantAsync()
    {
        LlamaBackend b = Hardware.WantedBackend;
        if (OperatingSystem.IsWindows())
            return b switch
            {
                LlamaBackend.Cuda => (@"^llama-.*-bin-win-cuda-13[\d.]*-x64\.zip$", @"^cudart-.*win-cuda-13[\d.]*-x64\.zip$", "Windows CUDA 13", "cuda13"),
                LlamaBackend.Vulkan => (@"^llama-.*-bin-win-vulkan-x64\.zip$", null, "Windows Vulkan", "vulkan"),
                _ => (@"^llama-.*-bin-win-cpu-x64\.zip$", null, "Windows CPU", "cpu"),
            };
        if (b == LlamaBackend.Cuda)
        {
            (int Major, int Minor)? cuda = await SystemInfo.DriverCudaAsync();
            if (cuda is { Major: >= 13 })
                return (@"^llama-.*-bin-ubuntu-cuda-13[\d.]*-x64\.tar\.gz$", @"^cudart-.*ubuntu-cuda-13[\d.]*-x64\.tar\.gz$", "Linux CUDA 13", "cuda13");
            if (cuda is { Major: 12 })
                return (@"^llama-.*-bin-ubuntu-cuda-12[\d.]*-x64\.tar\.gz$", @"^cudart-.*ubuntu-cuda-12[\d.]*-x64\.tar\.gz$", "Linux CUDA 12", "cuda12");
        }
        if (b == LlamaBackend.Cpu)
            return (@"^llama-.*-bin-ubuntu-x64\.tar\.gz$", null, "Linux CPU", "cpu");
        return (@"^llama-.*-bin-ubuntu-vulkan-x64\.tar\.gz$", null, "Linux Vulkan", "vulkan");
    }

    private const string VariantFile = "local-ai-variante.txt";

    /// <summary>
    /// Installierte llama.cpp-Variante (cuda13, cuda12, vulkan, cpu). Ältere Installationen ohne Vermerk: Windows hatte nur
    /// CUDA 13 (erkennbar an ggml-cuda.dll), unter Linux unbekannt (null = nicht vergleichen).
    /// </summary>
    public static string? InstalledLlamaVariant()
    {
        try
        {
            string f = Path.Combine(Paths.LlamaCpp, VariantFile);
            if (File.Exists(f)) return File.ReadAllText(f).Trim();
            if (OperatingSystem.IsWindows())
                return File.Exists(Path.Combine(Paths.LlamaCpp, "ggml-cuda.dll")) ? "cuda13"
                     : File.Exists(Path.Combine(Paths.LlamaCpp, "ggml-vulkan.dll")) ? "vulkan" : null;
        }
        catch { }
        return null;
    }

    private static string VariantLabel(string key) => key switch
    {
        "cuda13" => "CUDA 13", "cuda12" => "CUDA 12", "vulkan" => "Vulkan", "cpu" => "CPU", _ => key,
    };

    /// <summary>PyTorch-Paketquelle für ComfyUI unter Linux, passend zum NVIDIA-Treiber.</summary>
    private static async Task<string> TorchIndexAsync()
    {
        (int Major, int Minor)? cuda = await SystemInfo.DriverCudaAsync();
        return cuda is { Major: >= 13 } ? "https://download.pytorch.org/whl/cu130"
             : cuda is { Major: 12 } ? "https://download.pytorch.org/whl/cu128"
             : "https://download.pytorch.org/whl/cpu";
    }

    private async Task ComfyAsync(SwapClient swap)
    {
        ProgressInfo = "entlade ComfyUI …";
        if (SwapClient.ProcessRunning()) await swap.UnloadAsync("comfyui_auto");
        await Task.Delay(3000);
        if (!OperatingSystem.IsWindows())
        {
            // Linux: auf den neuesten Release-Tag wechseln, danach fehlende Python-Pakete nachinstallieren
            Release rel = await ReleaseAsync("comfyanonymous/ComfyUI") ?? throw new Exception("kein Release gefunden");
            ProgressInfo = "ComfyUI wird aktualisiert (Terminalfenster) …";
            string tag = Platform.Quote(rel.Tag);
            int c = await Platform.TerminalAsync(
                "set -e\n" +
                "cd ComfyUI\n" +
                $"git fetch --depth 1 origin tag {tag}\n" +
                $"git checkout -f {tag}\n" +
                "../venv/bin/python -m pip install -r requirements.txt",
                "ComfyUI-Update", Paths.ComfyUI, Paths.Log("comfyui-update.log"));
            if (c != 0) throw new Exception($"Update endete mit Code {c} (Protokoll: Data/Logs/comfyui-update.log, falls kein Terminal da war)");
            await RecipeNodesAsync();   // fehlende Zusatzknoten und Pakete nachholen (ältere Installationen)
            return;
        }
        string upd = Path.Combine(Paths.ComfyUI, "update");
        ProgressInfo = "ComfyUI wird aktualisiert (Konsolenfenster) …";
        // Stabile Version (letzter Release-Tag), danach fehlende Python-Pakete nachinstallieren
        int code = await VisibleAsync("cmd.exe",
            "/c title ComfyUI-Update && update_comfyui_stable.bat nopause && " +
            "..\\python_embeded\\python.exe -s -m pip install -r ..\\ComfyUI\\requirements.txt", upd);
        if (code != 0) throw new Exception($"Update-Skript endete mit Code {code}");
        await RecipeNodesAsync();   // fehlende Zusatzknoten und Pakete nachholen (ältere Installationen)
    }

    private async Task StrataAsync(SwapClient swap)
    {
        ProgressInfo = "beende Strata …";
        if (SwapClient.ProcessRunning()) await swap.UnloadAsync();
        else await Task.Run(() => Platform.StopStrata(30000));
        ProgressInfo = OperatingSystem.IsWindows() ? "Strata wird aktualisiert (Konsolenfenster) …" : "Strata wird aktualisiert (Terminalfenster) …";
        int code = await Platform.TerminalAsync("strata update", "Strata-Update", Paths.Root, Paths.Log("strata-update.log"));
        if (code != 0) throw new Exception($"strata update endete mit Code {code}");
    }

    // ------------------------------------------------------------------ Neu installieren

    /// <summary>ComfyUI Portable (NVIDIA) aus dem GitHub-Release nach Tools\ComfyUI, dazu der Zusatzknoten der Rezepte.</summary>
    private async Task InstallComfyAsync()
    {
        if (!OperatingSystem.IsWindows()) { await InstallComfyLinuxAsync(); return; }
        const string name = "ComfyUI_windows_portable_nvidia.7z";
        Release rel = await ReleaseAsync("comfyanonymous/ComfyUI") ?? throw new Exception("kein Release gefunden");
        var file = rel.Files.FirstOrDefault(d => d.Name == name);
        if (file.Url == null) throw new Exception($"{name} fehlt im Release {rel.Tag}");
        string archive = await LoadAsync(file.Url, file.Name, file.Size);

        string disabled = Path.Combine(WorkFolder, "ComfyUI_entpackt");
        if (Directory.Exists(disabled)) Directory.Delete(disabled, true);
        Directory.CreateDirectory(disabled);
        ProgressInfo = "entpacke ComfyUI … (einige Minuten)";
        // Windows-eigenes tar (bsdtar) kann 7z – kein 7-Zip nötig
        int code = await ProcessAsync(Path.Combine(Environment.SystemDirectory, "tar.exe"), $"-xf \"{archive}\" -C \"{disabled}\"");
        if (code != 0) throw new Exception($"Entpacken fehlgeschlagen (tar Code {code}). Windows 10 kann evtl. kein 7z – dann {name} von Hand nach Tools\\ComfyUI entpacken.");
        string source = Directory.GetDirectories(disabled).FirstOrDefault(d => Directory.Exists(Path.Combine(d, "python_embeded")))
                        ?? throw new Exception("python_embeded nicht im Archiv gefunden");
        bool leftover = ComfyIsLeftover();   // Rest einer Deinstallation: Modelle, eigene Knoten usw. übernehmen
        string? aside = Directory.Exists(Paths.ComfyUI) ? Paths.ComfyUI + "_alt_" + DateTime.Now.ToString("yyyyMMdd-HHmmss") : null;
        if (aside != null) Directory.Move(Paths.ComfyUI, aside);
        Directory.Move(source, Paths.ComfyUI);
        Directory.Delete(disabled, true);
        File.Delete(archive);
        if (leftover) RestoreComfyLeftovers(aside);

        // Zusatzknoten, die Rezepte brauchen (Hochskalieren in Kacheln); eigene Knoten verknüpft CustomNodes.Check
        await RecipeNodesAsync();
        CustomNodes.Check();
    }

    /// <summary>
    /// Linux: ComfyUI (neuester Release-Tag) per git nach Tools/ComfyUI/ComfyUI, eigene Python-Umgebung in Tools/ComfyUI/venv
    /// mit PyTorch passend zum Treiber, dann die Pakete aus requirements.txt. Läuft im Terminalfenster (dauert einige Minuten).
    /// </summary>
    private async Task InstallComfyLinuxAsync()
    {
        if (Setup.FindInPath("git") == null) throw new Exception("git fehlt: sudo apt install git");
        if (Setup.FindInPath("python3") == null) throw new Exception("python3 fehlt: sudo apt install python3 python3-venv");
        Release rel = await ReleaseAsync("comfyanonymous/ComfyUI") ?? throw new Exception("kein Release gefunden");
        string index = await TorchIndexAsync();
        bool leftover = ComfyIsLeftover();   // Rest einer Deinstallation: Modelle, eigene Knoten usw. übernehmen
        string? aside = Directory.Exists(Paths.ComfyUI) ? Paths.ComfyUI + "_alt_" + DateTime.Now.ToString("yyyyMMdd-HHmmss") : null;
        if (aside != null) Directory.Move(Paths.ComfyUI, aside);
        Directory.CreateDirectory(Paths.ComfyUI);
        ProgressInfo = "ComfyUI wird installiert (Terminalfenster, einige Minuten) …";
        int code = await Platform.TerminalAsync(
            "set -e\n" +
            $"git clone --depth 1 --branch {Platform.Quote(rel.Tag)} https://github.com/comfyanonymous/ComfyUI.git ComfyUI\n" +
            "python3 -m venv venv\n" +
            "venv/bin/python -m pip install --upgrade pip\n" +
            $"venv/bin/python -m pip install torch torchvision torchaudio --index-url {index}\n" +
            "venv/bin/python -m pip install -r ComfyUI/requirements.txt",
            "ComfyUI-Installation", Paths.ComfyUI, Paths.Log("comfyui-install.log"));
        if (code != 0 || !Setup.ComfyPresent())
            throw new Exception($"Installation endete mit Code {code}. Fehlt python3-venv? sudo apt install python3-venv " +
                                "(Protokoll: Data/Logs/comfyui-install.log, falls kein Terminal da war)");
        if (leftover) RestoreComfyLeftovers(aside);

        // Zusatzknoten, die Rezepte brauchen (Hochskalieren in Kacheln); eigene Knoten verknüpft CustomNodes.Check
        await RecipeNodesAsync();
        CustomNodes.Check();
    }

    /// <summary>Zusatzknoten der Rezepte: gekacheltes Hochskalieren (MultiDiffusion bzw. Ultimate SD Upscale mit Tile-ControlNet).</summary>
    private async Task RecipeNodesAsync()
    {
        await NodesFromGitHubAsync("Mooshieblob1/ComfyUI-MooshieTiledDiffusion", "ComfyUI-MooshieTiledDiffusion");
        await NodesFromGitHubAsync("ssitu/ComfyUI_UltimateSDUpscale", "ComfyUI_UltimateSDUpscale");
        // Das ZIP enthält das Git-Submodul nicht; bei leerem Ordner lädt der Knoten das Skript beim ersten Start selbst
        Directory.CreateDirectory(Path.Combine(Paths.ComfyUI, "ComfyUI", "custom_nodes", "ComfyUI_UltimateSDUpscale",
                                               "repositories", "ultimate_sd_upscale"));
        // Mehr Details beim Malen (Rezept-Feld detail_daemon, Illustrious); braucht matplotlib
        await NodesFromGitHubAsync("Jonseed/ComfyUI-Detail-Daemon", "ComfyUI-Detail-Daemon");
        await RecipePackagesAsync();
    }

    /// <summary>Python-Pakete für Rezepte und Bild-MCP (beide laufen mit ComfyUIs Python): matplotlib für Detail Daemon,
    /// ultralytics zum Erkennen von Gesichtern und Händen. ultralytics ohne Abhängigkeiten: sonst kämen opencv-python
    /// (mit Fenster-Bibliotheken) und weitere Pakete mit; nötig sind nur diese (Test 09.12.2026, numpy/torch bleiben).</summary>
    private const string DetectPackages = "ultralytics==8.4.231 ultralytics-thop==2.2.5 opencv-python-headless==5.1.0.95 " +
                                          "polars==2.2.0 polars-runtime-32==2.2.0";

    private async Task RecipePackagesAsync()
    {
        ProgressInfo = "installiere Python-Pakete für die Rezepte …";
        int code = OperatingSystem.IsWindows()
            ? await VisibleAsync("cmd.exe", "/c title ComfyUI-Pakete && python_embeded\\python.exe -s -m pip install matplotlib && " +
                                 "python_embeded\\python.exe -s -m pip install --no-deps " + DetectPackages, Paths.ComfyUI)
            : await Platform.TerminalAsync("set -e\nvenv/bin/python -m pip install matplotlib\n" +
                                           "venv/bin/python -m pip install --no-deps " + DetectPackages,
                                           "ComfyUI-Pakete", Paths.ComfyUI, Paths.Log("comfyui-packages.log"));
        if (code != 0) throw new Exception($"Python-Pakete für die Rezepte: Installation endete mit Code {code}");
    }

    /// <summary>ComfyUI-Knoten als ZIP vom GitHub-Repo (Standardzweig) nach custom_nodes\name.</summary>
    private async Task NodesFromGitHubAsync(string repo, string name)
    {
        string target = Path.Combine(Paths.ComfyUI, "ComfyUI", "custom_nodes", name);
        if (Directory.Exists(target)) return;
        ProgressInfo = $"lade Knoten {name} …";
        string zip = await LoadAsync($"https://api.github.com/repos/{repo}/zipball", name + ".zip", 0);
        string tmp = Extract(zip);
        string content = Directory.GetDirectories(tmp).FirstOrDefault() ?? tmp;   // GitHub packt alles in <repo>-<commit>\
        Directory.Move(content, target);
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
    }

    /// <summary>ffmpeg (essentials, gyan.dev) nach Tools\ffmpeg – neu oder als Update (alte Version: ffmpeg_alt).</summary>
    private async Task FfmpegAsync()
    {
        Release rel = await ReleaseAsync("GyanD/codexffmpeg") ?? throw new Exception("kein Release gefunden");
        var file = rel.Files.FirstOrDefault(d => Regex.IsMatch(d.Name, @"^ffmpeg-.*-essentials_build\.zip$"));
        if (file.Url == null) throw new Exception("keine essentials-ZIP im Release " + rel.Tag);
        string zip = await LoadAsync(file.Url, file.Name, file.Size);
        ProgressInfo = "entpacke ffmpeg …";
        string tmp = Extract(zip);
        string source = Directory.GetDirectories(tmp).FirstOrDefault(d => File.Exists(Path.Combine(d, "bin", "ffmpeg.exe")))
                        ?? throw new Exception("bin\\ffmpeg.exe nicht im ZIP");
        string target = Path.GetDirectoryName(Path.GetDirectoryName(FfmpegExe))!;
        if (Directory.Exists(target))
        {
            string old = target + "_alt";
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(target, old);
        }
        Directory.Move(source, target);
        Directory.Delete(tmp, true);
    }

    /// <summary>Strata mit dem offiziellen Installationsskript (sichtbares Fenster). Modelle richtet der Nutzer danach ein.</summary>
    private async Task InstallStrataAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            // Linux: install.sh von Strata laden und im Terminalfenster ausführen (kann Rückfragen stellen)
            string script = await LoadAsync("https://github.com/Niko1221/Strata/releases/latest/download/install.sh", "strata-install.sh", 0);
            ProgressInfo = "Strata wird installiert (Terminalfenster) …";
            int c = await Platform.TerminalAsync($"sh {Platform.Quote(script)}", "Strata-Installation", Paths.Root,
                                                 Paths.Log("strata-install.log"));
            try { File.Delete(script); } catch { }
            Setup.RefreshPath();
            if (!Setup.StrataPresent()) throw new Exception($"Strata ist nach der Installation nicht zu finden (Code {c}).");
            return;
        }
        ProgressInfo = "Strata wird installiert (Konsolenfenster) …";
        int code = await VisibleAsync("powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -Command \"irm -TimeoutSec 120 https://github.com/Niko1221/Strata/releases/latest/download/install.ps1 | iex; " +
            "Write-Host ''; Write-Host 'Fertig. Modell einrichten: siehe docs\\install-windows.de.md, Schritt 4 (Datenordner Data\\Strata).'; Read-Host 'Enter schliesst das Fenster'\"",
            Paths.Root);
        Setup.RefreshPath();
        if (!Setup.StrataPresent()) throw new Exception($"Strata ist nach der Installation nicht zu finden (Code {code}).");
    }

    /// <summary>
    /// exllamav3 über TabbyAPI installieren bzw. aktualisieren: uv (astral-sh/uv) nach Tools\uv, TabbyAPI (Zweig main) nach
    /// Tools\TabbyAPI, dann holt uv Python 3.12 und installiert TabbyAPI samt PyTorch (CUDA 13 bzw. 12 je nach Treiber) und
    /// exllamav3 in die venv Tools\TabbyAPI\venv. Bei einem Update bleibt die venv (nur Geändertes wird nachgeladen),
    /// der alte Quelltext liegt danach in TabbyAPI_alt. Läuft sichtbar im Konsolen- bzw. Terminalfenster.
    /// </summary>
    private async Task TabbyAsync(SwapClient swap, bool install)
    {
        string extra = await TabbyExtraAsync();
        await UvAsync();

        // TabbyAPI: Quelltext des Zweigs main
        ProgressInfo = "lade TabbyAPI …";
        string zip = await LoadAsync("https://api.github.com/repos/theroyallab/tabbyAPI/zipball/main", "tabbyAPI.zip", 0);
        string tmp = Extract(zip);
        string source = Directory.GetDirectories(tmp).FirstOrDefault(d => File.Exists(Path.Combine(d, "main.py")))
                        ?? throw new Exception("main.py nicht im TabbyAPI-Archiv");

        if (!install)
        {
            ProgressInfo = "entlade die Modelle …";
            if (SwapClient.ProcessRunning()) await swap.UnloadAsync();
            await Task.Delay(2000);
        }
        string folder = Paths.TabbyApi, old = folder + "_alt";
        if (Directory.Exists(folder))
        {
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(folder, old);
        }
        Directory.Move(source, folder);
        Directory.Delete(tmp, true);
        if (Directory.Exists(Path.Combine(old, "venv")))
        {
            Directory.Move(Path.Combine(old, "venv"), Path.Combine(folder, "venv"));   // Umgebung behalten
            foreach (string f in new[] { "config.yml", "api_tokens.yml" })            // eigene Einstellungen behalten
                if (File.Exists(Path.Combine(old, f))) File.Copy(Path.Combine(old, f), Path.Combine(folder, f), true);
        }

        ProgressInfo = (install ? "exllamav3 wird installiert" : "exllamav3 wird aktualisiert")
                       + (OperatingSystem.IsWindows() ? " (Konsolenfenster, einige Minuten) …" : " (Terminalfenster, einige Minuten) …");
        int code = await TabbyPackagesAsync(folder, extra);
        if (code != 0 || !Setup.TabbyPresent() || ExLlama.InstalledVersion() == null)
            throw new Exception($"Die Installation endete mit Code {code}." +
                                (OperatingSystem.IsWindows() ? "" : " Protokoll: Data/Logs/exllamav3-install.log, falls kein Terminal da war.") +
                                (Directory.Exists(old) ? " Der alte Stand liegt in Tools\\TabbyAPI_alt." : ""));
        Directory.CreateDirectory(Paths.Exl3Models);
    }

    /// <summary>uv (astral-sh/uv) nach Tools\uv – klein, wird bei jeder Installation frisch geladen. Gemeinsam für exllamav3 und SearXNG.</summary>
    private async Task UvAsync()
    {
        ProgressInfo = "lade uv …";
        Release uvRelease = await ReleaseAsync("astral-sh/uv") ?? throw new Exception("kein uv-Release gefunden");
        string uvName = OperatingSystem.IsWindows() ? "uv-x86_64-pc-windows-msvc.zip" : "uv-x86_64-unknown-linux-gnu.tar.gz";
        var uvFile = uvRelease.Files.FirstOrDefault(d => d.Name == uvName);
        if (uvFile.Url == null) throw new Exception($"{uvName} fehlt im uv-Release {uvRelease.Tag}");
        string uvTmp = Extract(await LoadAsync(uvFile.Url, uvFile.Name, uvFile.Size));
        string uvExe = Platform.Exe("uv");
        string uvSource = Directory.GetFiles(uvTmp, uvExe, SearchOption.AllDirectories).FirstOrDefault()
                          ?? throw new Exception(uvExe + " nicht im uv-Archiv");
        Directory.CreateDirectory(Paths.Uv);
        foreach (string f in Directory.GetFiles(Path.GetDirectoryName(uvSource)!))   // uv und uvx
            File.Copy(f, Path.Combine(Paths.Uv, Path.GetFileName(f)), true);
        Directory.Delete(uvTmp, true);
    }

    /// <summary>Neuester Stand von SearXNG (Zweig master): Version „2026.12.11-810901e“ (Datum des Commits und Kurzform) und Commit.</summary>
    private async Task<(string Version, string Sha)> SearXngLatestAsync()
    {
        using JsonDocument doc = JsonDocument.Parse(await gh.GetStringAsync("https://api.github.com/repos/searxng/searxng/commits/master"));
        string sha = Json.Text(doc.RootElement, "sha") ?? throw new Exception("kein Commit von SearXNG gefunden");
        string? date = doc.RootElement.TryGetProperty("commit", out JsonElement c) && c.TryGetProperty("committer", out JsonElement who)
            ? Json.Text(who, "date") : null;
        string day = DateTime.TryParse(date, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out DateTime d)
            ? d.ToString("yyyy.MM.dd") : "0000.00.00";
        return ($"{day}-{sha[..7]}", sha);
    }

    /// <summary>
    /// SearXNG installieren bzw. aktualisieren: uv, Quelltext des neuesten Commits nach Tools\SearXNG (nur das Paket searx),
    /// Python-Umgebung per uv. Bei einem Update bleiben venv und settings.yml, der alte Stand liegt danach in SearXNG_alt.
    /// Den Dienst beendet vorher der Aufrufer (ManagerController), er startet danach von selbst wieder.
    /// </summary>
    private async Task SearXngAsync(bool install)
    {
        await UvAsync();
        (string version, string sha) = await SearXngLatestAsync();
        ProgressInfo = "lade SearXNG …";
        string zip = await LoadAsync($"https://api.github.com/repos/searxng/searxng/zipball/{sha}", "searxng.zip", 0);
        string source = Path.Combine(WorkFolder, "searxng");
        if (Directory.Exists(source)) Directory.Delete(source, true);
        SearXng.ExtractSource(zip, source);
        File.Delete(zip);
        await File.WriteAllTextAsync(Path.Combine(source, "version.txt"), version);

        string folder = SearXng.Folder, old = folder + "_alt";
        if (Directory.Exists(folder))
        {
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(folder, old);
        }
        Directory.Move(source, folder);
        foreach (string keep in SearXng.Kept)   // Umgebung und Einstellungen behalten
        {
            string from = Path.Combine(old, keep), to = Path.Combine(folder, keep);
            if (Directory.Exists(from)) Directory.Move(from, to);
            else if (File.Exists(from)) File.Copy(from, to, true);
        }

        ProgressInfo = (install ? "SearXNG wird installiert" : "SearXNG wird aktualisiert")
                       + (OperatingSystem.IsWindows() ? " (Konsolenfenster, etwa eine Minute) …" : " (Terminalfenster, etwa eine Minute) …");
        int code = await SearXngPackagesAsync(folder);
        if (code != 0 || !SearXng.Present())
            throw new Exception($"Die Installation endete mit Code {code}. Protokoll: Data/Logs/searxng-install.log." +
                                (Directory.Exists(old) ? " Der alte Stand liegt in Tools\\SearXNG_alt." : ""));
    }

    /// <summary>venv in &lt;folder&gt; anlegen (falls sie fehlt) und die Pakete aus requirements.txt per uv abgleichen. Rückgabe: Exit-Code.</summary>
    private static async Task<int> SearXngPackagesAsync(string folder)
    {
        const string check = "import flask, lxml, curl_cffi, msgspec, babel; print(); print('SearXNG: Pakete vollständig')";
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(WorkFolder);
            string script = Path.Combine(WorkFolder, "searxng-install.cmd");
            string uv = Path.Combine(Paths.Uv, "uv.exe");
            await File.WriteAllTextAsync(script,
                "@echo off\r\nchcp 65001 >nul\r\n" +
                $"set \"UV_PYTHON_INSTALL_DIR={Path.Combine(Paths.Uv, "python")}\"\r\n" +
                $"set \"UV_CACHE_DIR={Path.Combine(Paths.Uv, "cache")}\"\r\n" +
                "set \"UV_PYTHON_PREFERENCE=only-managed\"\r\n" +
                $"cd /d \"{folder}\"\r\n" +
                $"if not exist venv\\Scripts\\python.exe \"{uv}\" venv --python 3.12 venv || goto error\r\n" +
                // bis zu drei Versuche wie bei exllamav3 (Virenscanner sperrt frisch entpackte Dateien kurz)
                "set tries=0\r\n:install\r\nset /a tries+=1\r\n" +
                $"\"{uv}\" pip install --python venv\\Scripts\\python.exe -r requirements.txt && goto installed\r\n" +
                "if %tries% geq 3 goto error\r\n" +
                "echo.\r\necho Fehler beim Installieren - neuer Versuch in 5 Sekunden (%tries% von 3 fehlgeschlagen) ...\r\n" +
                "ping -n 6 127.0.0.1 >nul\r\ngoto install\r\n:installed\r\n" +
                $"venv\\Scripts\\python.exe -c \"{check}\" || goto error\r\n" +
                "exit /b 0\r\n" +
                ":error\r\necho.\r\necho Installation fehlgeschlagen - Fenster schliesst nach Tastendruck.\r\npause >nul\r\nexit /b 1\r\n",
                new UTF8Encoding(false));
            int code = await Platform.TerminalAsync($"\"{script}\"", "SearXNG-Installation", folder, Paths.Log("searxng-install.log"));
            try { File.Delete(script); } catch { }
            return code;
        }
        string uvLinux = Platform.Quote(Path.Combine(Paths.Uv, "uv"));
        return await Platform.TerminalAsync(
            "set -e\n" +
            $"export UV_PYTHON_INSTALL_DIR={Platform.Quote(Path.Combine(Paths.Uv, "python"))}\n" +
            $"export UV_CACHE_DIR={Platform.Quote(Path.Combine(Paths.Uv, "cache"))}\n" +
            "export UV_PYTHON_PREFERENCE=only-managed\n" +
            $"[ -x venv/bin/python ] || {uvLinux} venv --python 3.12 venv\n" +
            "for i in 1 2 3; do\n" +
            $"  {uvLinux} pip install --python venv/bin/python -r requirements.txt && break\n" +
            "  [ \"$i\" = 3 ] && exit 1\n" +
            "  echo; echo \"Fehler beim Installieren - neuer Versuch in 5 Sekunden ($i von 3 fehlgeschlagen) ...\"; sleep 5\n" +
            "done\n" +
            $"venv/bin/python -c \"{check}\"",
            "SearXNG-Installation", folder, Paths.Log("searxng-install.log"));
    }

    /// <summary>Paket-Variante für TabbyAPI nach dem NVIDIA-Treiber: „cu13“ bzw. „cu12“ (mindestens CUDA 12.8).</summary>
    private static async Task<string> TabbyExtraAsync()
    {
        (int Major, int Minor)? cuda = await SystemInfo.DriverCudaAsync();
        if (cuda == null)
            throw new Exception("exllamav3 braucht eine NVIDIA-Grafikkarte mit Treiber – nvidia-smi fehlt oder nennt keine CUDA-Version.");
        if (cuda is { Major: < 12 } or { Major: 12, Minor: < 8 })
            throw new Exception($"Der NVIDIA-Treiber kann nur CUDA {cuda.Value.Major}.{cuda.Value.Minor} – exllamav3 braucht mindestens CUDA 12.8. Bitte den Treiber aktualisieren.");
        return cuda.Value.Major >= 13 ? "cu13" : "cu12";
    }

    /// <summary>
    /// venv in &lt;folder&gt; anlegen (falls sie fehlt) und mit dem Quelltext abgleichen: uv installiert, was TabbyAPI vorgibt
    /// (auch ältere Versionen). Sichtbar im Konsolen- bzw. Terminalfenster, bis zu drei Versuche. Rückgabe: Exit-Code.
    /// </summary>
    private static async Task<int> TabbyPackagesAsync(string folder, string extra)
    {
        string check = "import torch, exllamav3, importlib.metadata as m; print(); print('exllamav3', m.version('exllamav3'), '- PyTorch', torch.__version__, '- CUDA:', torch.cuda.is_available())";
        int code;
        if (OperatingSystem.IsWindows())
        {
            // Eigene .cmd-Datei: bei Fehlern bleibt das Fenster offen
            Directory.CreateDirectory(WorkFolder);   // beim Zurückspielen wurde vorher nichts geladen
            string script = Path.Combine(WorkFolder, "tabby-install.cmd");
            string uv = Path.Combine(Paths.Uv, "uv.exe");
            await File.WriteAllTextAsync(script,
                "@echo off\r\nchcp 65001 >nul\r\n" +
                $"set \"UV_PYTHON_INSTALL_DIR={Path.Combine(Paths.Uv, "python")}\"\r\n" +
                $"set \"UV_CACHE_DIR={Path.Combine(Paths.Uv, "cache")}\"\r\n" +
                "set \"UV_PYTHON_PREFERENCE=only-managed\"\r\n" +
                $"cd /d \"{folder}\"\r\n" +
                $"if not exist venv\\Scripts\\python.exe \"{uv}\" venv --python 3.12 venv || goto error\r\n" +
                // Bis zu drei Versuche: Unter Windows meldet uv gelegentlich "Zugriff verweigert" beim Umbenennen im Cache
                // (Virenscanner prüft gerade frisch entpackte Dateien); Geladenes bleibt im Cache, der nächste Versuch ist schnell
                "set tries=0\r\n:install\r\nset /a tries+=1\r\n" +
                $"\"{uv}\" pip install --python venv\\Scripts\\python.exe \".[{extra}]\" && goto installed\r\n" +
                "if %tries% geq 3 goto error\r\n" +
                "echo.\r\necho Fehler beim Installieren - neuer Versuch in 5 Sekunden (%tries% von 3 fehlgeschlagen) ...\r\n" +
                "ping -n 6 127.0.0.1 >nul\r\ngoto install\r\n:installed\r\n" +   // 5 s warten, auch ohne Konsoleneingabe
                $"venv\\Scripts\\python.exe -c \"{check}\" || goto error\r\n" +
                "exit /b 0\r\n" +
                ":error\r\necho.\r\necho Installation fehlgeschlagen - Fenster schliesst nach Tastendruck.\r\npause >nul\r\nexit /b 1\r\n",
                new UTF8Encoding(false));
            code = await Platform.TerminalAsync($"\"{script}\"", "exllamav3-Installation", folder, Paths.Log("exllamav3-install.log"));
            try { File.Delete(script); } catch { }
        }
        else
        {
            string uv = Platform.Quote(Path.Combine(Paths.Uv, "uv"));
            code = await Platform.TerminalAsync(
                "set -e\n" +
                $"export UV_PYTHON_INSTALL_DIR={Platform.Quote(Path.Combine(Paths.Uv, "python"))}\n" +
                $"export UV_CACHE_DIR={Platform.Quote(Path.Combine(Paths.Uv, "cache"))}\n" +
                "export UV_PYTHON_PREFERENCE=only-managed\n" +
                $"[ -x venv/bin/python ] || {uv} venv --python 3.12 venv\n" +
                // bis zu drei Versuche, wie unter Windows
                "for i in 1 2 3; do\n" +
                $"  {uv} pip install --python venv/bin/python '.[{extra}]' && break\n" +
                "  [ \"$i\" = 3 ] && exit 1\n" +
                "  echo; echo \"Fehler beim Installieren - neuer Versuch in 5 Sekunden ($i von 3 fehlgeschlagen) ...\"; sleep 5\n" +
                "done\n" +
                $"venv/bin/python -c \"{check}\"",
                "exllamav3-Installation", folder, Paths.Log("exllamav3-install.log"));
        }
        return code;
    }

    /// <summary>
    /// FastFlowLM installieren bzw. aktualisieren. Windows: flm-setup.msi aus dem GitHub-Release mit msiexec (Fenster von Windows,
    /// fragt nach Administratorrechten). Linux: NPU-Treiber und XRT (Paketquelle ppa:lemonade-team/stable), dann das .deb des
    /// Releases per apt, Speicherlimit (memlock) – im Terminalfenster mit sudo.
    /// </summary>
    private async Task FlmAsync(SwapClient swap, bool install)
    {
        Release rel = await ReleaseAsync(Flm.Repo) ?? throw new Exception("kein FastFlowLM-Release gefunden");
        if (!install)
        {
            ProgressInfo = "beende FastFlowLM …";
            await StopFlmAsync(swap);
        }
        if (OperatingSystem.IsWindows())
        {
            var file = rel.Files.FirstOrDefault(d => d.Name.Equals("flm-setup.msi", StringComparison.OrdinalIgnoreCase));
            if (file.Url == null) file = rel.Files.FirstOrDefault(d => d.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
            if (file.Url == null) throw new Exception("kein Installationsprogramm (.msi) im Release " + rel.Tag);
            string msi = await LoadAsync(file.Url, file.Name, file.Size);
            ProgressInfo = (install ? "FastFlowLM wird installiert" : "FastFlowLM wird aktualisiert") + " (Fenster von Windows, Administratorrechte) …";
            string log = Paths.Log("flm-install.log");
            int code = await ElevatedAsync("msiexec.exe", $"/i \"{msi}\" /qb /norestart /l*v \"{log}\"");
            try { File.Delete(msi); } catch { }
            if (code is 1223 or 1602) throw new Exception("Abgebrochen – die Installation braucht Administratorrechte.");
            if (code is not (0 or 3010 or 1641))
                throw new Exception($"Das Installationsprogramm endete mit Code {code}"
                                    + (code is 1625 or 1730 or 1925 ? " (Administratorrechte fehlen oder sind per Richtlinie gesperrt)" : "")
                                    + ". Protokoll: Data\\Logs\\flm-install.log");
            Setup.RefreshPath();
            Flm.Forget();
            if (!Flm.Present()) throw new Exception("flm.exe ist nach der Installation nicht zu finden. Protokoll: Data\\Logs\\flm-install.log");
            if (code is 3010 or 1641) ProgressInfo = "FastFlowLM installiert – Windows möchte neu starten";
        }
        else
        {
            var debs = rel.Files.Where(d => d.Name.EndsWith(".deb", StringComparison.OrdinalIgnoreCase) && d.Name.Contains("amd64", StringComparison.OrdinalIgnoreCase)).ToList();
            if (debs.Count == 0) debs = rel.Files.Where(d => d.Name.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)).ToList();
            if (debs.Count == 0) throw new Exception($"kein .deb im Release {rel.Tag} – Anleitung: https://fastflowlm.com/docs/install_lin/");
            string? osVersion = OsReleaseValue("VERSION_ID");   // z. B. 24.04, 26.04
            var deb = debs.FirstOrDefault(d => osVersion != null && d.Name.Contains(osVersion));
            if (deb.Url == null) deb = debs[0];
            string file = await LoadAsync(deb.Url, deb.Name, deb.Size);
            ProgressInfo = (install ? "FastFlowLM wird installiert" : "FastFlowLM wird aktualisiert") + " (Terminalfenster, sudo) …";
            int code = await Platform.TerminalAsync(
                "set -e\n" +
                "command -v apt-get >/dev/null || { echo 'Automatisch geht das nur mit apt (Ubuntu/Debian). Anleitung: https://fastflowlm.com/docs/install_lin/'; exit 2; }\n" +
                (install
                    ? "echo 'FastFlowLM braucht den NPU-Treiber (amdxdna) und XRT aus der Paketquelle ppa:lemonade-team/stable.'\n" +
                      "command -v add-apt-repository >/dev/null || sudo apt-get install -y software-properties-common\n" +
                      "sudo add-apt-repository -y ppa:lemonade-team/stable\n" +
                      "sudo apt-get update\n" +
                      // Kernel ab 7.0 bringt amdxdna mit, ältere brauchen das DKMS-Paket
                      "pkgs=libxrt-npu2\n" +
                      "[ \"$(uname -r | cut -d. -f1)\" -ge 7 ] || pkgs=\"$pkgs amdxdna-dkms\"\n" +
                      "sudo apt-get install -y $pkgs\n"
                    : "") +
                $"sudo apt-get install -y {Platform.Quote(file)}\n" +
                "if [ \"$(ulimit -l)\" != unlimited ]; then\n" +
                "  printf '* soft memlock unlimited\\n* hard memlock unlimited\\n' | sudo tee /etc/security/limits.d/99-fastflowlm.conf >/dev/null\n" +
                "  echo; echo 'Speicherlimit (memlock) für die NPU gesetzt – gilt nach dem nächsten Anmelden bzw. Neustart.'\n" +
                "fi\n" +
                "echo; flm validate || echo 'flm validate meldet ein Problem – evtl. erst nach einem Neustart in Ordnung.'",
                "FastFlowLM-Installation", Paths.Root, Paths.Log("flm-install.log"));
            try { File.Delete(file); } catch { }
            Setup.RefreshPath();
            Flm.Forget();
            if (code != 0 || !Flm.Present())
                throw new Exception($"Die Installation endete mit Code {code} (Protokoll: Data/Logs/flm-install.log, falls kein Terminal da war).");
        }
        await Flm.ReadAsync();
    }

    /// <summary>NPU-Modelle entladen und flm-Prozesse beenden (vor Update und Deinstallation).</summary>
    private static async Task StopFlmAsync(SwapClient swap)
    {
        if (SwapClient.ProcessRunning()) await swap.UnloadAsync();
        foreach (Process p in Process.GetProcessesByName("flm")) { Platform.Terminate(p, 3000); p.Dispose(); }
        await Task.Delay(1500);
    }

    /// <summary>Wert aus /etc/os-release (Linux), z. B. VERSION_ID → „24.04“.</summary>
    private static string? OsReleaseValue(string key)
    {
        try
        {
            foreach (string line in File.ReadLines("/etc/os-release"))
                if (line.StartsWith(key + "=", StringComparison.Ordinal)) return line[(key.Length + 1)..].Trim('"');
        }
        catch { }
        return null;
    }

    /// <summary>Programm mit Administratorrechten starten (UAC-Abfrage) und auf das Ende warten. 1223 = Abfrage abgelehnt.</summary>
    private static async Task<int> ElevatedAsync(string file, string arguments)
    {
        try
        {
            using Process p = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = true, Verb = "runas" })
                              ?? throw new Exception(file + " startet nicht");
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return 1223; }
    }

    private static async Task StopAllAsync(SwapClient swap)
    {
        if (SwapClient.ProcessRunning())
        {
            await swap.UnloadAsync();
            await Task.Delay(2000);
            SwapClient.Exit();
            await Task.Delay(1500);
        }
    }

    // ------------------------------------------------------------------ Hilfen

    private async Task<string> LoadAsync(string url, string name, long size)
    {
        string folder = WorkFolder;
        Directory.CreateDirectory(folder);
        string target = Path.Combine(folder, name);
        using HttpResponseMessage r = await dl.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        r.EnsureSuccessStatusCode();
        long total = r.Content.Headers.ContentLength ?? size;
        await using Stream source = await r.Content.ReadAsStreamAsync();
        await using FileStream fs = File.Create(target);
        var buffer = new byte[1 << 20];
        long readBytes = 0;
        int n;
        while ((n = await source.ReadAsync(buffer)) > 0)
        {
            await fs.WriteAsync(buffer.AsMemory(0, n));
            readBytes += n;
            ProgressInfo = total > 0 ? $"lade {name} … {100 * readBytes / total} %" : $"lade {name} … {readBytes >> 20} MB";
        }
        return target;
    }

    /// <summary>Archiv (.zip oder .tar.gz) in einen neuen Ordner im Arbeitsordner entpacken und löschen.</summary>
    private static string Extract(string archive)
    {
        string name = Path.GetFileName(archive);
        name = name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ? name[..^7] : Path.GetFileNameWithoutExtension(name);
        string target = Path.Combine(WorkFolder, name);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        ExtractTo(archive, target);
        File.Delete(archive);
        return target;
    }

    /// <summary>.zip oder .tar.gz entpacken. Bei .tar.gz bleiben Ausführungsrechte und symbolische Links (Linux-Bibliotheken) erhalten.</summary>
    private static void ExtractTo(string archive, string target)
    {
        Directory.CreateDirectory(target);
        if (archive.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || archive.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            using FileStream fs = File.OpenRead(archive);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            System.Formats.Tar.TarFile.ExtractToDirectory(gz, target, true);
        }
        else ZipFile.ExtractToDirectory(archive, target, true);
    }

    private static Task<string> OutputAsync(string file, string arguments, int ms = 20000) =>
        OutputAsync(new ProcessStartInfo(file, arguments), ms);

    private static async Task<string> OutputAsync(ProcessStartInfo psi, int ms = 20000)
    {
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        using Process p = Process.Start(psi) ?? throw new Exception(psi.FileName + " startet nicht");
        Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(ms);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
        return await o + "\n" + await e;
    }

    /// <summary>Programm unsichtbar ausführen und auf das Ende warten (ohne Zeitlimit, z. B. Entpacken).</summary>
    private static async Task<int> ProcessAsync(string file, string arguments)
    {
        using Process p = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new Exception(file + " startet nicht");
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    /// <summary>Konsolenfenster sichtbar starten (Fortschritt fuer den Nutzer) und auf das Ende warten.</summary>
    private static async Task<int> VisibleAsync(string file, string arguments, string folder)
    {
        using Process p = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = true,
            WorkingDirectory = folder,
            WindowStyle = ProcessWindowStyle.Normal,
        }) ?? throw new Exception(file + " startet nicht");
        await p.WaitForExitAsync();
        return p.ExitCode;
    }
}
