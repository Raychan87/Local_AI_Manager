using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Was im Kopf einer GGUF-Datei steht – genug für Fähigkeiten und eine VRAM-Schätzung. Liest nur den Kopf
/// (Metadaten + Tensorliste), lokal aus der Datei oder als Stream von Hugging Face (meist wenige MB).
/// </summary>
internal sealed class GgufInfo
{
    public string Architecture = "";
    public string? Name, SizeClass, Template;
    public int Layers, ContextTrained, Embedding, Vocabulary, Experts, ExpertsActive, FileType = -1;
    public int[] HeadKv = Array.Empty<int>();   // je Schicht (0 = keine Aufmerksamkeit, z. B. lineare Schichten)
    public int Heads, KeyLength, ValueLength, KvLoraRank, RopeDim, FullAttentionEvery, SlidingWindow, SwaPattern;
    public bool[] SwaLayers = Array.Empty<bool>();   // je Schicht: true = nur Sliding Window (kleiner KV-Cache)
    public int LoopCount = 1, LoopStart, LoopEnd;    // Schichten LoopStart..LoopEnde-1 laufen mehrfach (eigener KV je Durchlauf)

    /// <summary>Nutzt Schicht l nur das Sliding Window?</summary>
    public bool IsSwa(int l) =>
        SlidingWindow > 0 && (SwaLayers.Length > 0 ? l < SwaLayers.Length && SwaLayers[l] : SwaPattern > 1 && (l + 1) % SwaPattern != 0);

    /// <summary>Wie oft Schicht l je Token durchlaufen wird (Loop-Architekturen).</summary>
    public int Passes(int l) => LoopCount > 1 && l >= LoopStart && l < LoopEnd ? LoopCount : 1;
    public long ParameterCount;
    public bool IsMmproj, HasImage, HasAudio;
    /// <summary>LoRA-Datei (kein ganzes Modell); dazu die Breite und Zahl der Schichten, für die sie gemacht ist (0 = unbekannt).</summary>
    public bool IsLora;
    public int LoraEmbedding, LoraLayers;
    /// <summary>Art des Bild-Projektors einer mmproj-Datei (clip.projector_type), z. B. „qwen3vl_merger“, „gemma3“.</summary>
    public string? Projector;
    public int Parts = 1;
    /// <summary>Empfohlene Sampling-Werte des Herstellers (general.sampling.*), schon in API-Namen: temperature, top_p …</summary>
    public Dictionary<string, string> Sampling = new();

    // Tensorgrößen in Byte
    public long Total, EmbeddingSize, Output;
    public long[] LayerBytes = Array.Empty<long>(), ExpertBytes = Array.Empty<long>();

    public bool IsMoe => Experts > 1;

    /// <summary>Gleiche Architektur, andere Dateigröße (andere Quantisierung): Tensorgrößen anteilig umrechnen.</summary>
    public GgufInfo Scaled(long size)
    {
        var k = (GgufInfo)MemberwiseClone();
        double f = Total > 0 ? (double)size / Total : 1;
        k.Total = size;
        k.EmbeddingSize = (long)(EmbeddingSize * f);
        k.Output = (long)(Output * f);
        k.LayerBytes = LayerBytes.Select(x => (long)(x * f)).ToArray();
        k.ExpertBytes = ExpertBytes.Select(x => (long)(x * f)).ToArray();
        return k;
    }
    public bool CanUseTools => Template != null && Regex.IsMatch(Template, @"\btools\b");
    public bool CanThink => Template != null && Regex.IsMatch(Template, @"<think>|enable_thinking|reasoning_content|thinking", RegexOptions.IgnoreCase);

    public string Quantization => FileType switch
    {
        0 => "F32", 1 => "F16", 2 => "Q4_0", 3 => "Q4_1", 7 => "Q8_0", 8 => "Q5_0", 9 => "Q5_1", 10 => "Q2_K",
        11 => "Q3_K_S", 12 => "Q3_K_M", 13 => "Q3_K_L", 14 => "Q4_K_S", 15 => "Q4_K_M", 16 => "Q5_K_S", 17 => "Q5_K_M",
        18 => "Q6_K", 19 => "IQ2_XXS", 20 => "IQ2_XS", 21 => "Q2_K_S", 22 => "IQ3_XS", 23 => "IQ3_XXS", 24 => "IQ1_S",
        25 => "IQ4_NL", 26 => "IQ3_S", 27 => "IQ3_M", 28 => "IQ2_S", 29 => "IQ2_M", 30 => "IQ4_XS", 31 => "IQ1_M",
        32 => "BF16", 36 => "TQ1_0", 37 => "TQ2_0", 38 => "MXFP4",
        _ => "",
    };

    /// <summary>Parameterzahl lesbar: "8.2B", "30B (A3B)".</summary>
    public string? ParameterText
    {
        get
        {
            if (SizeClass is { Length: > 0 }) return SizeClass;
            return ParameterCount > 0 ? Gguf.ParameterText(ParameterCount) : null;
        }
    }
}

internal static class Gguf
{
    private static readonly Dictionary<string, GgufInfo> cache = new(StringComparer.OrdinalIgnoreCase);

    public static string ParameterText(long n) => n >= 1e9 ? $"{n / 1e9:0.#}B" : $"{n / 1e6:0}M";

    /// <summary>Kopf einer lokalen Datei (bei geteilten Modellen Teil 1 + Größe aller Teile). null = unlesbar.</summary>
    public static GgufInfo? Read(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            string key = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            lock (cache) if (cache.TryGetValue(key, out GgufInfo? old)) return old;
            long total = fi.Length;
            Match part = Regex.Match(fi.Name, @"^(.*)-\d{5}-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase);
            if (part.Success)
                total = Directory.GetFiles(fi.DirectoryName!, $"{part.Groups[1].Value}-*-of-{part.Groups[2].Value}.gguf").Sum(f => new FileInfo(f).Length);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            GgufInfo g = Parse(fs, fi.Length, total);
            lock (cache) cache[key] = g;
            return g;
        }
        catch { return null; }
    }

    /// <summary>Kopf aus einem Stream (z. B. HTTP); teilGroesse = Größe dieser Datei, gesamt = alle Teile.</summary>
    public static GgufInfo Parse(Stream s, long partSize, long total)
    {
        var r = new Reader(s);
        if (r.U32() != 0x46554747) throw new InvalidDataException(Lang.T("models.notAGgufFile"));
        uint version = r.U32();
        if (version < 2) throw new InvalidDataException(Lang.T("models.ggufVersion1Is"));
        long tensors = (long)r.U64();
        long kvCount = (long)r.U64();

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var g = new GgufInfo { Total = total };
        for (long i = 0; i < kvCount; i++)
        {
            string key = r.Text();
            uint type = r.U32();
            // Große Arrays (Tokenizer) nur zählen bzw. überspringen
            if (type == 9)
            {
                uint et = r.U32();
                long n = (long)r.U64();
                if (key == "tokenizer.ggml.tokens") g.Vocabulary = (int)n;
                if (et is 4 or 5 && n <= 4096) { var a = new int[n]; for (int k = 0; k < n; k++) a[k] = (int)r.U32(); values[key] = a; }
                else if (et == 7 && n <= 4096) { var a = new bool[n]; for (int k = 0; k < n; k++) a[k] = r.U8() != 0; values[key] = a; }
                else for (long k = 0; k < n; k++) r.Skip(et);
                continue;
            }
            values[key] = r.ValueOf(type);
        }

        string arch = values.GetValueOrDefault("general.architecture") as string ?? "";
        g.Architecture = arch;
        g.Name = values.GetValueOrDefault("general.name") as string;
        g.SizeClass = values.GetValueOrDefault("general.size_label") as string;
        g.Template = values.GetValueOrDefault("tokenizer.chat_template") as string;
        g.FileType = Whole(values.GetValueOrDefault("general.file_type")) ?? -1;
        g.Parts = Whole(values.GetValueOrDefault("split.count")) ?? 1;
        g.IsMmproj = arch == "clip";
        g.IsLora = values.GetValueOrDefault("general.type") as string == "adapter" || values.ContainsKey("adapter.type");
        g.HasImage = values.GetValueOrDefault("clip.has_vision_encoder") is true;
        g.HasAudio = values.GetValueOrDefault("clip.has_audio_encoder") is true;
        if (g.IsMmproj && !g.HasAudio && !values.ContainsKey("clip.has_vision_encoder")) g.HasImage = true;
        g.Projector = values.GetValueOrDefault("clip.projector_type") as string ?? values.GetValueOrDefault("clip.vision.projector_type") as string;
        foreach (var (key, value) in values)
            if (key.StartsWith("general.sampling.", StringComparison.Ordinal) && SamplingDefaults.ApiName(key[17..]) is string api
                && SamplingDefaults.Text(value) is string text)
                g.Sampling[api] = text;

        int? A(string k) => Whole(values.GetValueOrDefault($"{arch}.{k}"));
        g.Layers = A("block_count") ?? 0;
        g.ContextTrained = A("context_length") ?? 0;
        g.Embedding = A("embedding_length") ?? 0;
        g.Experts = A("expert_count") ?? 0;
        g.ExpertsActive = A("expert_used_count") ?? 0;
        g.KvLoraRank = A("attention.kv_lora_rank") ?? 0;
        g.RopeDim = A("rope.dimension_count") ?? 0;
        g.FullAttentionEvery = A("full_attention_interval") ?? 0;
        g.SlidingWindow = A("attention.sliding_window") ?? 0;
        object? pattern = values.GetValueOrDefault($"{arch}.attention.sliding_window_pattern");
        if (pattern is bool[] swa) g.SwaLayers = swa;
        else g.SwaPattern = Whole(pattern) ?? (arch.StartsWith("gemma3") ? 6 : arch == "gemma2" ? 2 : 0);
        g.LoopCount = Math.Max(1, A("loop.count") ?? 1);
        g.LoopStart = A("loop.start") ?? 0;
        g.LoopEnd = A("loop.end") ?? 0;

        object? heads = values.GetValueOrDefault($"{arch}.attention.head_count");
        g.Heads = heads is int[] ka ? ka.DefaultIfEmpty(0).Max() : Whole(heads) ?? 0;
        object? kv = values.GetValueOrDefault($"{arch}.attention.head_count_kv");
        g.HeadKv = new int[Math.Max(0, g.Layers)];
        for (int i = 0; i < g.HeadKv.Length; i++)
            g.HeadKv[i] = kv is int[] arr ? (i < arr.Length ? arr[i] : 0) : Whole(kv) ?? g.Heads;
        int headDim = g.Heads > 0 ? g.Embedding / g.Heads : 128;
        g.KeyLength = A("attention.key_length") ?? headDim;
        g.ValueLength = A("attention.value_length") ?? headDim;

        // Tensorliste: Namen, Typ, Offset → Größen über die Abstände
        var list = new List<(string Name, ulong Offset, long Elements)>();
        for (long t = 0; t < tensors; t++)
        {
            string name = r.Text();
            uint dims = r.U32();
            long el = 1;
            long[] size = new long[Math.Min(dims, 8)];
            for (int d = 0; d < dims; d++) { long x = (long)r.U64(); el *= x; if (d < size.Length) size[d] = x; }
            if (g.IsLora) ReadLoraSize(g, name, size);
            r.U32();   // Typ
            list.Add((name, r.U64(), el));
        }
        long alignment = Whole(values.GetValueOrDefault("general.alignment")) ?? 32;
        long dataStart = (r.Position + alignment - 1) / alignment * alignment;
        list.Sort((a, b) => a.Offset.CompareTo(b.Offset));

        g.ParameterCount = list.Sum(t => t.Elements);
        var layer = new long[Math.Max(1, g.Layers)];
        var experts = new long[layer.Length];
        long seen = 0, inLayers = 0, extraLayers = 0;
        for (int i = 0; i < list.Count; i++)
        {
            long end = i + 1 < list.Count ? (long)list[i + 1].Offset : partSize - dataStart;
            long b = Math.Max(0, end - (long)list[i].Offset);
            seen += b;
            string n = list[i].Name;
            Match m = Regex.Match(n, @"^blk\.(\d+)\.");
            if (m.Success)
            {
                int l = int.Parse(m.Groups[1].Value);
                if (l < layer.Length) { layer[l] += b; if (n.Contains("_exps")) experts[l] += b; inLayers += b; }
                else extraLayers += b;   // z. B. MTP-/NextN-Schichten: liegen bei voller Auslagerung auf der GPU
            }
            else if (n.StartsWith("token_embd")) g.EmbeddingSize += b;
            else g.Output += b;   // output, output_norm, …
        }
        g.Output += extraLayers;

        // Geteilte Dateien: Teil 1 kennt nicht alle Tensoren → den Rest gleichmäßig auf die Schichten verteilen
        long rest = total - seen;
        if (rest > 0 && g.Layers > 0 && g.Parts > 1)
        {
            int unseen = layer.Count(x => x == 0);
            double expShare = inLayers > 0 ? (double)experts.Sum() / inLayers : 0;
            long perLayer = rest / Math.Max(1, unseen);
            for (int l = 0; l < layer.Length; l++)
                if (layer[l] == 0) { layer[l] = perLayer; experts[l] = (long)(perLayer * expShare); }
        }
        else if (g.Layers == 0) layer[0] = total;
        g.LayerBytes = layer;
        g.ExpertBytes = experts;
        return g;
    }

    /// <summary>Breite des Grundmodells aus den Matrizen einer LoRA: Eingang von lora_a bzw. Ausgang von lora_b.</summary>
    private static void ReadLoraSize(GgufInfo g, string name, long[] size)
    {
        if (Regex.Match(name, @"^blk\.(\d+)\.") is not { Success: true } m) return;
        g.LoraLayers = Math.Max(g.LoraLayers, int.Parse(m.Groups[1].Value) + 1);
        if (g.LoraEmbedding > 0 || size.Length < 2) return;
        if (Regex.IsMatch(name, @"\.(attn_q|attn_k|attn_v|attn_qkv|ffn_gate|ffn_up)\.weight\.lora_a$")) g.LoraEmbedding = (int)size[0];
        else if (Regex.IsMatch(name, @"\.(attn_output|ffn_down)\.weight\.lora_b$")) g.LoraEmbedding = (int)size[1];
    }

    private static int? Whole(object? o) => o switch
    {
        int i => i, long l => (int)Math.Min(int.MaxValue, l), uint u => (int)Math.Min(int.MaxValue, u),
        ulong ul => (int)Math.Min(int.MaxValue, ul), short s => s, ushort us => us, byte b => b, sbyte sb => sb,
        _ => null,
    };

    /// <summary>Kleiner Binärleser, der auch auf nicht-suchbaren Streams (HTTP) funktioniert.</summary>
    private sealed class Reader
    {
        private readonly Stream s;
        private readonly byte[] buffer = new byte[8];
        public long Position { get; private set; }
        public Reader(Stream s) { this.s = s; }

        private void Fill(byte[] target, int n)
        {
            int readBytes = 0;
            while (readBytes < n)
            {
                int k = s.Read(target, readBytes, n - readBytes);
                if (k <= 0) throw new EndOfStreamException(Lang.T("models.ggufHeaderIncomplete"));
                readBytes += k;
            }
            Position += n;
        }

        public byte U8() { Fill(buffer, 1); return buffer[0]; }
        public uint U32() { Fill(buffer, 4); return BitConverter.ToUInt32(buffer, 0); }
        public ulong U64() { Fill(buffer, 8); return BitConverter.ToUInt64(buffer, 0); }

        public void NextCursor(long n)
        {
            if (s.CanSeek) { s.Seek(n, SeekOrigin.Current); Position += n; return; }
            var tmp = new byte[Math.Min(n, 1 << 16)];
            while (n > 0) { int k = (int)Math.Min(n, tmp.Length); Fill(tmp, k); n -= k; }
        }

        public string Text()
        {
            long n = (long)U64();
            if (n > 64 << 20) throw new InvalidDataException(Lang.T("models.ggufTextTooLong"));
            var b = new byte[n];
            Fill(b, (int)n);
            return Encoding.UTF8.GetString(b);
        }

        private static int WidthOf(uint type) => type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => -1 };

        public void Skip(uint type)
        {
            int b = WidthOf(type);
            if (b > 0) { NextCursor(b); return; }
            if (type == 8) { NextCursor((long)U64()); return; }
            if (type == 9) { uint et = U32(); long n = (long)U64(); for (long i = 0; i < n; i++) Skip(et); return; }
            throw new InvalidDataException(Lang.T("models.unknownGgufType") + type);
        }

        public object? ValueOf(uint type)
        {
            switch (type)
            {
                case 0: return U8();
                case 1: return (sbyte)U8();
                case 2: Fill(buffer, 2); return BitConverter.ToUInt16(buffer, 0);
                case 3: Fill(buffer, 2); return BitConverter.ToInt16(buffer, 0);
                case 4: return U32();
                case 5: return (int)U32();
                case 6: return BitConverter.UInt32BitsToSingle(U32());
                case 7: return U8() != 0;
                case 8: return Text();
                case 10: return U64();
                case 11: return (long)U64();
                case 12: return BitConverter.UInt64BitsToDouble(U64());
                default: Skip(type); return null;
            }
        }
    }
}

/// <summary>Geschätzter Speicherbedarf in Byte, aufgeteilt nach Grafikkarte und Arbeitsspeicher.</summary>
internal sealed record Estimate(long Weights, long Context, long Buffer, long Image, long WeightsRam, long ContextRam)
{
    /// <summary>In Image steckt auch eine LoRA (nur für die Beschriftung).</summary>
    public bool WithLora { get; init; }
    public long Gpu => Weights + Context + Buffer + Image;
    public long Ram => WeightsRam + ContextRam;
}

internal static class VramEstimate
{
    /// <summary>Byte je Element für die KV-Cache-Typen von llama.cpp.</summary>
    public static double CacheBytes(string type) => type.ToLowerInvariant() switch
    {
        "f32" => 4, "f16" or "bf16" => 2, "q8_0" => 34 / 32.0, "q5_1" => 24 / 32.0, "q5_0" => 22 / 32.0,
        "q4_1" => 20 / 32.0, "q4_0" or "iq4_nl" => 18 / 32.0, _ => 2,
    };

    /// <summary>
    /// ngl: Schichten auf der GPU (≥ Schichten+1 = alles, 0 = nur CPU); cpuMoe: Experten der ersten N Schichten im RAM.
    /// Grob nach llama.cpp: Einbettung bleibt im RAM, Ausgabe-Schicht kommt bei voller Auslagerung mit, KV-Cache dort, wo die Schicht liegt.
    /// </summary>
    public static Estimate Calculate(GgufInfo g, int context, int ngl, int cpuMoe, string ctk, string ctv, bool flashAttn, long mmproj, bool cpuOnly)
    {
        int n = Math.Max(1, g.Layers);
        if (cpuOnly) ngl = 0;
        int onGpu = Math.Clamp(ngl, 0, n);
        int first = n - onGpu;   // Schichten erste..n-1 liegen auf der GPU
        bool outputGpu = ngl > n;

        long weight = 0, weightRam = g.EmbeddingSize;
        for (int l = 0; l < g.LayerBytes.Length; l++)
        {
            long b = g.LayerBytes[l], exp = l < g.ExpertBytes.Length ? g.ExpertBytes[l] : 0;
            if (l >= first)
            {
                if (l < cpuMoe) { weight += b - exp; weightRam += exp; }
                else weight += b;
            }
            else weightRam += b;
        }
        if (outputGpu) weight += g.Output; else weightRam += g.Output;

        // KV-Cache je Schicht
        double bk = CacheBytes(ctk), bv = CacheBytes(ctv);
        double kv = 0, kvRam = 0;
        for (int l = 0; l < n; l++)
        {
            double perToken;
            if (g.KvLoraRank > 0) perToken = (g.KvLoraRank + g.RopeDim) * bk;   // MLA (DeepSeek): komprimierter Cache
            else
            {
                int kvk = l < g.HeadKv.Length ? g.HeadKv[l] : g.Heads;
                if (g.FullAttentionEvery > 1 && (l + 1) % g.FullAttentionEvery != 0) kvk = 0;   // lineare Schichten
                perToken = kvk * (g.KeyLength * bk + g.ValueLength * bv);
            }
            int ctx = g.IsSwa(l) ? Math.Min(context, g.SlidingWindow + 512) : context;
            double b = perToken * ctx * g.Passes(l);
            if (l >= first) kv += b; else kvRam += b;
        }

        long buffer = 0;
        if (onGpu > 0 || outputGpu)
        {
            // Rechenpuffer: Logits für einen Batch (512) + Grundbedarf; ohne Flash Attention die Aufmerksamkeitsmatrix
            buffer = 300L << 20;                                     // CUDA-Kontext
            buffer += 200L << 20;
            if (outputGpu) buffer += (long)g.Vocabulary * 512 * 4;
            if (!flashAttn) buffer += (long)Math.Max(1, g.Heads) * context * 512 * 4;   // KQ-Matrix f32
        }
        long image = mmproj > 0 && !cpuOnly ? mmproj + (150L << 20) : 0;
        long imageRam = mmproj > 0 && cpuOnly ? mmproj : 0;
        return new Estimate(weight, (long)kv, buffer, image, weightRam + imageRam, (long)kvRam);
    }

    /// <summary>Größter Kontext (in 1k-Schritten, höchstens der trainierte), der noch in budget Byte GPU passt.</summary>
    public static int MaxContext(GgufInfo g, long budget, int ngl, int cpuMoe, string ctk, string ctv, bool fa, long mmproj)
    {
        int upper = Math.Max(1024, g.ContextTrained > 0 ? g.ContextTrained : 131072);
        if (Calculate(g, 1024, ngl, cpuMoe, ctk, ctv, fa, mmproj, false).Gpu > budget) return 0;
        int lo = 1, hi = upper / 1024;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Calculate(g, mid * 1024, ngl, cpuMoe, ctk, ctv, fa, mmproj, false).Gpu <= budget) lo = mid; else hi = mid - 1;
        }
        return lo * 1024;
    }
}
