using System.Diagnostics;

namespace Local_AI_Chat;

/// <summary>
/// GIF und animiertes WebP für Modelle mit Video: llama.cpp liest beide nur als Standbild (mtmd-helper.cpp: erst als Bild,
/// WebP als Einzelbild), MP4/WebM dagegen als Video. Deshalb wird umgewandelt – Reihenfolge laut Nutzer (13.12.2026):
/// 1. ffmpeg aus Tools\ffmpeg im Local-AI-Ordner (Linux: auch aus dem PATH, wie der Manager),
/// 2. sonst nimmt die Oberfläche die Animation als WebM auf,
/// 3. sonst bekommt das Modell wie Modelle ohne Video 12 Einzelbilder.
/// </summary>
internal static class AnimationVideo
{
    private static readonly Lazy<string?> Ffmpeg = new(Find);

    /// <summary>ffmpeg gefunden (dann nimmt die Oberfläche nichts auf).</summary>
    public static bool Available => Ffmpeg.Value != null;

    private static string? Find()
    {
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        if (AppLog.FindRoot() is string root && Path.Combine(root, "Tools", "ffmpeg", "bin", exe) is string own && File.Exists(own)) return own;
        if (OperatingSystem.IsWindows()) return null;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            if (Path.Combine(dir, exe) is string f && File.Exists(f)) return f;
        return null;
    }

    /// <summary>Animation in ein MP4 umwandeln (gerade Kantenlängen, yuv420p: liest jeder Decoder). false = ffmpeg fehlt oder Fehler.</summary>
    public static async Task<bool> ConvertAsync(string input, string output, CancellationToken ct)
    {
        if (Ffmpeg.Value is not string ffmpeg) return false;
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", input, "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                                     "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-an", output })
            start.ArgumentList.Add(a);
        try
        {
            using Process p = Process.Start(start)!;
            Task<string> error = p.StandardError.ReadToEndAsync(ct);
            _ = p.StandardOutput.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
            if (p.ExitCode == 0 && File.Exists(output) && new FileInfo(output).Length > 0) return true;
            AppLog.Info($"ffmpeg: Animation nicht umgewandelt (Exitcode {p.ExitCode}): {(await error).Trim().ReplaceLineEndings(" ")}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppLog.Info("ffmpeg: Animation nicht umgewandelt: " + ex.Message); }
        try { File.Delete(output); } catch { }
        return false;
    }
}
