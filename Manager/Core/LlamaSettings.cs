using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

internal enum Placement { Gpu, Mixed, Cpu }

/// <summary>
/// Die Einstellungen eines llama.cpp-Modells, gelesen aus dem cmd-Block in config.yaml und wieder dorthin geschrieben.
/// Bekannte Schalter werden zu Feldern, alles andere bleibt unverändert in <see cref="Weitere"/>.
/// </summary>
internal sealed class LlamaSettings
{
    public string ProgramName = "${llama}";
    public string ModelPath = "";       // wie in cmd, z. B. ${modelle}/x.gguf
    public string? MmprojPath;
    /// <summary>LoRA (--lora bzw. --lora-scaled) und ihre Stärke, 1 = voll. Mehrere LoRAs: die weiteren bleiben in More.</summary>
    public string? LoraPath;
    public double LoraScale = 1;
    public Placement Placement = Placement.Gpu;
    public int GpuLayers = 99;        // nur bei Gemischt
    public int CpuMoe;                   // Experten der ersten N Schichten im RAM (MoE)
    public int Context = 32768;
    public string CacheK = "f16", CacheV = "f16";
    public string FlashAttn = "on";      // on/off/auto
    public int Threads;                  // 0 = Vorgabe von llama.cpp
    public List<string> More = new();

    // aus dem übrigen Block
    public string Name = "";
    public int Ttl = 1800;
    public bool VisionMeta;
    /// <summary>Versteht Videos (metadata.video): Chat schickt Animationen als Video; dazu --video-ffmpeg-dir.</summary>
    public bool VideoMeta;
    /// <summary>Versteht Ton (metadata.audio), laut mmproj-Datei. Der Chat sendet noch keinen Ton.</summary>
    public bool AudioMeta;
    /// <summary>Anfrage-Parameter (filters.setParams), verschachtelte mit Punkt: chat_template_kwargs.enable_thinking.</summary>
    public List<KeyValuePair<string, string>> Params = new();

    public static readonly string[] CacheTypes = { "f16", "q8_0", "q4_0" };

    public LlamaSettings Copy()
    {
        var k = (LlamaSettings)MemberwiseClone();
        k.More = new List<string>(More);
        k.Params = new List<KeyValuePair<string, string>>(Params);
        return k;
    }

    /// <summary>Kurzbeschreibung für die Liste: "GPU · 32k · q8".</summary>
    public string Short => Placement switch
    {
        Placement.Gpu => "GPU",
        Placement.Mixed => Lang.T("models.gpu0Layers", GpuLayers),
        _ => "CPU",
    } + $" · {Context / 1024}k" + (CacheK != "f16" ? $" · KV {CacheK}" : "") + (LoraPath != null ? " · LoRA" : "");

    // ------------------------------------------------------------------ Pfade

    /// <summary>Pfad aus cmd (${modelle}/x.gguf, Data/Models/x.gguf, absolut) → Datei auf der Platte.</summary>
    public static string Resolve(string path)
    {
        string p = Paths.Native(Without(path).Replace("${modelle}", LlamaModels.ModelFolder));
        return Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(Paths.Root, p));
    }

    public string ModelFile => Resolve(ModelPath);
    public string? MmprojFile => MmprojPath == null ? null : Resolve(MmprojPath);

    public string? LoraFile => LoraPath == null ? null : Resolve(LoraPath);

    /// <summary>Größe von mmproj und LoRA in Byte: beide liegen zusätzlich zum Modell im Speicher.</summary>
    public long ExtraSize => new[] { MmprojFile, LoraFile }.Sum(f => f != null && File.Exists(f) ? new FileInfo(f).Length : 0);

    /// <summary>
    /// Pfad für --lora-scaled. Der Schalter trennt am Doppelpunkt und lehnt „C:/…“ ab: dann relativ zum Hauptordner (dort läuft
    /// llama-swap). null = geht nicht (anderes Laufwerk), die Stärke lässt sich dann nicht einstellen.
    /// </summary>
    public string? ScaledLoraPath()
    {
        if (LoraPath == null) return null;
        if (!LoraPath.Replace("${modelle}", LlamaModels.MacroInConfig() ?? LlamaModels.MacroValue).Contains(':')) return LoraPath;
        string rel = Path.GetRelativePath(Paths.Root, LoraFile!).Replace('\\', '/');
        return rel.Contains(':') ? null : rel;
    }

    public bool FullLora => Math.Abs(LoraScale - 1) < 0.001;

    /// <summary>--lora DATEI bzw. --lora-scaled DATEI:STÄRKE übernehmen; false = mehrere Dateien oder nicht lesbar.</summary>
    private bool ReadLora(string value, bool scaled)
    {
        if (LoraPath != null || value.Length == 0 || value.Contains(',')) return false;
        double scale = 1;
        if (scaled)
        {
            int colon = value.LastIndexOf(':');
            if (colon <= 0 || !double.TryParse(value[(colon + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out scale)) return false;
            value = value[..colon];
        }
        // relativ geschriebene Pfade (siehe ScaledLoraPath) wieder auf den Modellordner beziehen
        string full = Resolve(value);
        if (!value.StartsWith("${modelle}", StringComparison.Ordinal)
            && full.StartsWith(Path.GetFullPath(LlamaModels.ModelFolder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            value = "${modelle}/" + LlamaModels.Rel(full);
        (LoraPath, LoraScale) = (value, scale);
        return true;
    }

    // ------------------------------------------------------------------ Lesen

    /// <summary>Block eines Modells (Zeilen ab "  id:") auswerten.</summary>
    public static LlamaSettings FromBlock(IReadOnlyList<string> block)
    {
        var e = new LlamaSettings();
        string b = string.Join("\n", block);
        e.Name = Regex.Match(b, @"(?m)^    name:\s*(.+?)\s*$") is { Success: true } n ? ModelBlock.ReadScalar(n.Groups[1].Value) : "";
        if (Regex.Match(b, @"(?m)^    ttl:\s*(-?\d+)") is { Success: true } t) e.Ttl = int.Parse(t.Groups[1].Value);
        else e.Ttl = 0;
        e.VisionMeta = Regex.IsMatch(b, @"(?m)^      vision:\s*true");
        e.VideoMeta = e.VisionMeta && ModelBlock.ReadVideo(block);
        e.AudioMeta = ModelBlock.ReadAudio(block);
        e.Params = ModelBlock.ReadParams(block);
        e.ReadCmd(CmdText(block));
        return e;
    }

    /// <summary>Inhalt von cmd (Block "cmd: |" oder einzeilig).</summary>
    public static string CmdText(IReadOnlyList<string> block)
    {
        var (src, until) = CmdRange(block);
        if (src < 0) return "";
        string first = block[src].Trim()[4..].Trim();
        if (first is "|" or ">" or "|-" or ">-") return string.Join(" ", block.Skip(src + 1).Take(until - src - 1).Select(z => z.Trim()));
        return Without(first);
    }

    private static (int From, int Until) CmdRange(IReadOnlyList<string> block)
    {
        int src = -1;
        for (int i = 1; i < block.Count; i++) if (Regex.IsMatch(block[i], @"^    cmd:")) { src = i; break; }
        if (src < 0) return (-1, -1);
        int until = src + 1;
        while (until < block.Count && (block[until].Trim().Length == 0 || Indent(block[until]) > 4)) until++;
        while (until > src + 1 && block[until - 1].Trim().Length == 0) until--;
        return (src, until);
    }

    private void ReadCmd(string cmd)
    {
        List<string> t = Words(cmd);
        if (t.Count == 0) return;
        ProgramName = t[0];
        int? ngl = null;
        bool noDevice = false;
        bool faSeen = false;
        for (int i = 1; i < t.Count; i++)
        {
            string w = t[i];
            string? ValueOf() => i + 1 < t.Count ? t[++i] : null;
            int? Number() { string? v = ValueOf(); return int.TryParse(Without(v ?? ""), out int z) ? z : null; }
            switch (w)
            {
                case "-m": case "--model": ModelPath = Without(ValueOf() ?? ""); break;
                case "-mm": case "--mmproj": MmprojPath = ValueOf() is string mm ? Without(mm) : null; break;
                case "--lora": case "--lora-scaled":
                    string? lora = ValueOf();
                    if (!ReadLora(Without(lora ?? ""), w == "--lora-scaled")) { More.Add(w); if (lora != null) More.Add(lora); }
                    break;
                case "-ngl": case "--n-gpu-layers": case "--gpu-layers":
                    string? v = ValueOf();
                    ngl = v is "auto" or "all" ? 999 : int.TryParse(v, out int z) ? z : 999;
                    break;
                case "-dev": case "--device":
                    string? d = ValueOf();
                    if (d == "none") noDevice = true; else { More.Add(w); if (d != null) More.Add(d); }
                    break;
                case "-c": case "--ctx-size": Context = Number() ?? Context; break;
                case "-ctk": case "--cache-type-k": CacheK = ValueOf() ?? "f16"; break;
                case "-ctv": case "--cache-type-v": CacheV = ValueOf() ?? "f16"; break;
                case "-fa": case "--flash-attn":
                    faSeen = true;
                    if (i + 1 < t.Count && t[i + 1] is "on" or "off" or "auto" or "1" or "0") { string f = t[++i]; FlashAttn = f == "1" ? "on" : f == "0" ? "off" : f; }
                    else FlashAttn = "on";   // alte Form ohne Wert
                    break;
                case "-t": case "--threads": Threads = Number() ?? 0; break;
                case "-ncmoe": case "--n-cpu-moe": CpuMoe = Number() ?? 0; break;
                case "-cmoe": case "--cpu-moe": CpuMoe = 999; break;
                case "--video-ffmpeg-dir": ValueOf(); break;   // schreibt CmdLines je nach VideoMeta neu
                default: More.Add(w); break;
            }
        }
        if (!faSeen) FlashAttn = "auto";
        if (noDevice || ngl == 0) Placement = Placement.Cpu;
        else if (ngl is null or >= 99 && !(ngl < LayerCount())) Placement = Placement.Gpu;   // 99 = alle, außer das Modell hat mehr
        else { Placement = Placement.Mixed; GpuLayers = ngl.Value; }
    }

    /// <summary>Schichten des Modells laut GGUF-Kopf (wird gemerkt); 0 = Datei fehlt oder nicht lesbar.</summary>
    private int LayerCount()
    {
        try { return ModelPath.Length > 0 && File.Exists(ModelFile) ? Gguf.Read(ModelFile)?.Layers ?? 0 : 0; }
        catch { return 0; }
    }

    /// <summary>Wörter wie in einer Befehlszeile; Anführungszeichen bleiben erhalten (werden so zurückgeschrieben).</summary>
    public static List<string> Words(string s)
    {
        var list = new List<string>();
        var w = new StringBuilder();
        bool inQ = false;
        foreach (char c in s)
        {
            if (c == '"') { inQ = !inQ; w.Append(c); continue; }
            if (char.IsWhiteSpace(c) && !inQ) { if (w.Length > 0) { list.Add(w.ToString()); w.Clear(); } continue; }
            w.Append(c);
        }
        if (w.Length > 0) list.Add(w.ToString());
        return list;
    }

    private static string Without(string s) => s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;
    /// <summary>Pfad mit Leerzeichen in Anführungszeichen, sonst unverändert (die Felder selbst stehen ohne).</summary>
    private static string Quoted(string path) => path.Any(char.IsWhiteSpace) && !path.StartsWith('"') ? "\"" + path + "\"" : path;
    private static int Indent(string z) => z.Length - z.TrimStart(' ').Length;

    public static string YamlText(string s) =>
        Regex.IsMatch(s, @"^[\s\-?:,\[\]{}#&*!|>'""%@`]|: | #|\s$") ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : s;

    // ------------------------------------------------------------------ Schreiben

    /// <summary>Die Zeilen unter "cmd: |" (ohne Einrückung). In "cmd: |" ist "#" kein Kommentar – also keine Kommentare.</summary>
    public List<string> CmdLines()
    {
        var z = new List<string> { ProgramName, "-m " + Quoted(ModelPath) };
        if (MmprojPath != null) z.Add("--mmproj " + Quoted(MmprojPath));
        if (LoraPath != null)
            z.Add(!FullLora && ScaledLoraPath() is string sp
                ? "--lora-scaled " + Quoted(sp + ":" + LoraScale.ToString("0.###", CultureInfo.InvariantCulture)) : "--lora " + Quoted(LoraPath));
        string fa = FlashAttn is "on" or "off" ? $" -fa {FlashAttn}" : "";
        z.Add(Placement switch
        {
            Placement.Gpu => (LayerCount() >= 99 ? "-ngl 999" : "-ngl 99") + fa,
            Placement.Mixed => $"-ngl {GpuLayers}" + fa,
            _ => "--device none -ngl 0",
        });
        if (CpuMoe > 0 && Placement != Placement.Cpu) z.Add(CpuMoe >= 999 ? "--cpu-moe" : $"--n-cpu-moe {CpuMoe}");
        string kv = $"-c {Context}";
        if (CacheK != "f16") kv += $" -ctk {CacheK}";
        if (CacheV != "f16") kv += $" -ctv {CacheV}";
        if (Threads > 0) kv += $" -t {Threads}";
        z.Add(kv);
        // weitere Parameter: Schalter mit ihren Werten zusammen, eine Zeile je Schalter-Gruppe von bis zu ~80 Zeichen
        var textLine = new StringBuilder();
        foreach (string w in More)
        {
            if (w.StartsWith('-') && textLine.Length > 60) { z.Add(textLine.ToString()); textLine.Clear(); }
            if (textLine.Length > 0) textLine.Append(' ');
            textLine.Append(w);
        }
        if (textLine.Length > 0) z.Add(textLine.ToString());
        // Videos: llama.cpp zerlegt sie mit ffmpeg/ffprobe (nur mit mmproj; fehlt ffmpeg, bleibt der Schalter weg)
        if (VideoMeta && MmprojPath != null && FfmpegDir() is string dir) z.Add("--video-ffmpeg-dir " + Quoted(dir));
        return z;
    }

    /// <summary>
    /// Ordner mit ffmpeg und ffprobe für llama.cpp: Windows Tools/ffmpeg/bin (relativ wie ${llama}), Linux aus dem PATH.
    /// null = ffmpeg fehlt.
    /// </summary>
    public static string? FfmpegDir()
    {
        if (OperatingSystem.IsWindows())
            return File.Exists(Path.Combine(Paths.Root, "Tools", "ffmpeg", "bin", "ffmpeg.exe")) ? "Tools/ffmpeg/bin" : null;
        return Setup.FindInPath("ffmpeg") is string f ? Path.GetDirectoryName(f) : null;
    }

    /// <summary>Block mit diesen Einstellungen: name, cmd, ttl, metadata.vision und filters.setParams ersetzen, alles andere bleibt.</summary>
    public List<string> ApplyBlock(IReadOnlyList<string> old)
    {
        var b = old.ToList();

        // cmd
        var (src, until) = CmdRange(b);
        var cmd = new List<string> { "    cmd: |" };
        cmd.AddRange(CmdLines().Select(z => "      " + z));
        if (src >= 0) { b.RemoveRange(src, until - src); b.InsertRange(src, cmd); }
        else { b.InsertRange(1, cmd); }

        // name, ttl, metadata.vision, filters.setParams
        ModelBlock.SetCommon(b, ModelBlock.WithPrefix("llama.cpp", Name, Placement == Placement.Cpu), Ttl, VisionMeta, VisionMeta && VideoMeta, AudioMeta);
        ModelBlock.SetParams(b, Params);
        return b;
    }

    /// <summary>Neuer Block für ein frisch eingetragenes Modell.</summary>
    public List<string> NewBlock(string id, string? origin, string file)
    {
        var header = new List<string>
        {
            $"  {id}:   # GGUF {file}" + (origin != null ? $" von {origin}" : "") + $", hinzugefügt am {DateTime.Now:dd.MM.yyyy}",
        };
        return ApplyBlock(header);
    }

    /// <summary>Herkunft ("besitzer/repo") aus dem Kommentar der Kopfzeile.</summary>
    public static string? Origin(IReadOnlyList<string> block) =>
        block.Count > 0 && Regex.Match(block[0], @"#.*\bvon\s+([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+?)[,\s]") is { Success: true } m ? m.Groups[1].Value : null;
}
