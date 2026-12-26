using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Local_AI_Manager;

/// <summary>
/// Größter Kontext, mit dem ein Pack auf dieser Karte läuft. Starts: das Modell startet (bei MoE liegen Experten im RAM),
/// Fits: alles bleibt im VRAM. 0 = mit keinem Kontext.
/// </summary>
internal sealed record BasaltPlan(int Starts, int Fits);

/// <summary>
/// Speicherplan von Basalt („basalt --serve … --gpu-plan“, docs/configuration/gpus.md) schon vor dem Download: Basalt liest dafür
/// nur Dateikopf, „meta“ und die kleinen Verzeichnis-Abschnitte (zusammen etwa 10 MB). Diese werden geholt und in eine sonst
/// leere Datei gleicher Größe geschrieben (sparse, belegt nur die 10 MB), die danach gelöscht wird. Kein Modell wird geladen.
/// </summary>
internal static class BasaltPlanner
{
    private const long MaxSection = 64L << 20;
    /// <summary>
    /// VRAM, den Windows und offene Programme üblicherweise belegen (MB). Was darüber hinaus belegt ist (geladenes Modell, ComfyUI,
    /// Spiel), zählt als frei: gefragt ist, ob die Datei auf die Karte passt, nicht, was gerade läuft.
    /// </summary>
    private const int DesktopMb = 1800;

    private static readonly SemaphoreSlim downloads = new(3), plans = new(1);
    private static readonly Dictionary<string, (DateTime Time, BasaltPlan Plan)> cache = new(StringComparer.Ordinal);

    /// <summary>Lohnt der Plan? Mehrteilige Packs und Dateien, die sicher zu groß sind, bleiben bei der Schätzung.</summary>
    public static bool Possible(BasaltPack p, GpuInfo? gpu) =>
        Basalt.Present() && p.Parts.Count == 1 && gpu is { VramTotalMb: > 0 } g
        && (p.ExpertsInRam ? Basalt.Fit(p.Size, true, gpu).Fit != Fitness.Bad : p.Size <= (long)g.VramTotalMb << 20);

    /// <summary>Plan für ein Pack; null = Basalt kann ihn für dieses Modell nicht rechnen.</summary>
    public static async Task<BasaltPlan?> PlanAsync(BasaltPack p, CancellationToken ct)
    {
        string key = $"{p.Repo}/{p.Path}|{p.Size}";
        lock (cache) if (cache.TryGetValue(key, out var c) && DateTime.UtcNow - c.Time < TimeSpan.FromMinutes(10)) return c.Plan;

        string local = Basalt.Full(p.Target);
        bool have = p.Present && new FileInfo(local).Length == p.Size;
        string file = have ? local : Path.Combine(Path.GetTempPath(), $"local-ai-basalt-plan-{Guid.NewGuid():N}.basalt");
        try
        {
            if (!have)
            {
                await downloads.WaitAsync(ct);
                try { if (!await WriteStubAsync(p, file, ct)) return null; }
                finally { downloads.Release(); }
            }
            BasaltPlan? plan;
            await plans.WaitAsync(ct);
            try { plan = await RunAsync(file, p.Image == true); }
            finally { plans.Release(); }
            if (plan != null) lock (cache) cache[key] = (DateTime.UtcNow, plan);
            return plan;
        }
        finally
        {
            if (!have) try { File.Delete(file); } catch (Exception ex) { ManagerLog.Write($"Basalt-Plan: {file} nicht gelöscht: {ex.Message}"); }
        }
    }

    /// <summary>Datei in voller Größe, aber nur mit den Abschnitten für den Plan. false = Kopf unbrauchbar oder kein Sparse möglich.</summary>
    private static async Task<bool> WriteStubAsync(BasaltPack p, string file, CancellationToken ct)
    {
        byte[] head = await Basalt.RemoteBytesAsync(p.Repo, p.Path, 0, Basalt.HeadBytes, ct);
        if (Basalt.ParseSections(head) is not { } sections || !sections.TryGetValue("meta", out var meta) || meta.Size > MaxSection) return false;
        await using var f = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        // ohne Sparse würde Windows die ganze Modellgröße belegen – dann lieber kein Plan
        if (OperatingSystem.IsWindows() && !DeviceIoControl(f.SafeFileHandle, SetSparse, 0, 0, 0, 0, out _, 0)) return false;
        f.SetLength(p.Size);
        await f.WriteAsync(head, ct);
        foreach (var (name, s) in sections)
        {
            bool wanted = name == "meta" || name.EndsWith(".index", StringComparison.Ordinal) || name.EndsWith(".layout", StringComparison.Ordinal);
            if (!wanted || s.Part != 0 || s.Size <= 0 || s.Size > MaxSection || s.Offset < 0 || s.Offset + s.Size > p.Size) continue;
            byte[] b = await Basalt.RemoteBytesAsync(p.Repo, p.Path, s.Offset, (int)s.Size, ct);
            f.Seek(s.Offset, SeekOrigin.Begin);
            await f.WriteAsync(b, ct);
        }
        return true;
    }

    private static async Task<BasaltPlan?> RunAsync(string file, bool vision)
    {
        string arguments = $"--model \"{file}\" --serve --max-context {Basalt.DefaultContext}" + (vision ? " --vision" : "");
        if (await SystemInfo.GpuAsync() is GpuInfo g && g.VramUsedMb > DesktopMb)
            arguments += $" --plan-reclaim-mib 0:{g.VramUsedMb - DesktopMb}";
        (_, string text) = await Basalt.RunAsync(Basalt.Exe, arguments + " --gpu-plan", 40000);
        BasaltPlan? plan = Parse(text);
        if (plan == null) ManagerLog.Write("Basalt-Plan ohne Ergebnis: " + (text.Length > 400 ? text[..400] : text).ReplaceLineEndings(" "));
        return plan;
    }

    /// <summary>Antwort von --gpu-plan: memory.largest_context für den KV-Cache, den Basalt ohne Angabe nimmt.</summary>
    internal static BasaltPlan? Parse(string text)
    {
        string? line = text.Split('\n').FirstOrDefault(z => z.StartsWith('{'));
        if (line == null) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            if (Json.Field(doc.RootElement, "memory") is not JsonElement m || m.ValueKind != JsonValueKind.Object) return null;
            if (Json.Text(m, "kv") is not string kv || Json.Field(m, "largest_context") is not JsonElement all || Json.Field(all, kv) is not JsonElement e) return null;
            return Json.Number(e, "starts") is double starts ? new BasaltPlan((int)starts, (int)(Json.Number(e, "fits") ?? 0)) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Eignung beim gewählten Kontext; ohne Plan die Schätzung aus der Dateigröße.</summary>
    public static (Fitness Fit, string Short, string Text) Fit(BasaltPack p, GpuInfo? gpu, BasaltPlan? plan, int context)
    {
        if (plan == null)
        {
            var guess = Basalt.Fit(p.Size, p.ExpertsInRam, gpu);
            return guess with { Text = guess.Text + (guess.Fit is Fitness.Good or Fitness.Tight ? " " + Lang.T("basalt.planMissing") : "") };
        }
        string K(int tokens) => (tokens / 1024).ToString(CultureInfo.InvariantCulture) + "k";
        if (plan.Starts <= 0) return (Fitness.Bad, Lang.T("models.tooLarge2"), Lang.T("basalt.planNever"));
        if (context > plan.Starts) return (Fitness.Bad, Lang.T("basalt.planTooLongShort", K(plan.Starts)), Lang.T("basalt.planTooLong", K(context), K(plan.Starts)));
        return context <= plan.Fits
            ? (Fitness.Good, "✓ " + Lang.T("fit.good") + Lang.T("basalt.planUpTo", K(plan.Fits)), Lang.T("basalt.planFits", K(context), K(plan.Fits)))
            : (Fitness.Tight, Lang.T("basalt.fitRamShort") + Lang.T("basalt.planUpTo", K(plan.Starts)), Lang.T("basalt.planRam", K(context), K(plan.Starts)));
    }

    private const uint SetSparse = 0x900C4;   // FSCTL_SET_SPARSE

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, nint input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);
}
